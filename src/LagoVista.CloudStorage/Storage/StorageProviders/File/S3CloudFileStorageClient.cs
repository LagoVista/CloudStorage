using LagoVista.CloudStorage.Interfaces;
using LagoVista.CloudStorage.Interfaces.ConnectionSettings;
using LagoVista.CloudStorage.RuntimeControls;
using LagoVista.Core;
using LagoVista.Core.Validation;
using LagoVista.Core.PlatformSupport;
using LagoVista.IoT.Logging.Loggers;
using Minio;
using Minio.DataModel.Args;
using Minio.DataModel.ILM;
using Minio.Exceptions;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace LagoVista.CloudStorage.Storage.StorageProviders.File
{
    /// <summary>
    /// S3-compatible implementation of the provider-neutral cloud file storage contract.
    ///
    /// This client intentionally depends only on the S3 protocol client and provider-neutral
    /// connection settings. SeaweedFS-specific concepts must not leak into this class.
    /// </summary>
    public class S3CloudFileStorageClient : ICloudFileStorageClient
    {
        private const int NumberRetries = 5;
        private const int MaxPresignedUrlLifetimeSeconds = 7 * 24 * 60 * 60;
        private const int RetryBaseDelayMilliseconds = 250;
        private const int RetryJitterMilliseconds = 125;

        private static readonly object RetryRandomSync = new object();
        private static readonly Random RetryRandom = new Random();
        private static readonly HashSet<string> NonRetryableExceptionTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "AccessDeniedException",
            "AuthorizationException",
            "CredentialsProviderException",
            "EntityTooLargeException",
            "ForbiddenException",
            "InvalidBucketNameException",
            "InvalidEndpointException",
            "InvalidAccessKeyException",
            "InvalidSecretKeyException",
            "InvalidObjectNameException"
        };

        private readonly IAdminLogger _logger;
        private readonly IRuntimeControlService _runtimeControls;
        private bool DiagnosticsEnabled => _runtimeControls?.IsEnabled(RuntimeControlCatalog.S3FileStorageDiagnostics) == true;
        private readonly IS3ObjectStorageConnectionSettings _settings;
        private readonly IMinioClient _client;
        private readonly IMinioClient _readUrlClient;

        public S3CloudFileStorageClient(IS3ObjectStorageConnectionSettings settings, IAdminLogger adminLogger, IRuntimeControlService runtimeControls = null)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _logger = adminLogger ?? throw new ArgumentNullException(nameof(adminLogger));
            _runtimeControls = runtimeControls;
            _client = BuildClient(_settings.Host, _settings.Port, _settings.UseTls);
            _readUrlClient = BuildClient(_settings.PublicHost, _settings.PublicPort, _settings.PublicUseTls);
        }

        internal const string RetentionRuleId = "lagovista-container-retention";

        public async Task<InvokeResult> EnsureContainerAsync(string containerName, TimeSpan? retention = null)
        {
            if (String.IsNullOrWhiteSpace(containerName))
                throw new ArgumentNullException(nameof(containerName));
            if (retention.HasValue && !IsSupportedRetention(retention.Value))
                return InvokeResult.FromError("S3 container retention must be a positive whole number of days.");

            try
            {
                await EnsureBucketExistsAsync(containerName).ConfigureAwait(false);
                if (!retention.HasValue)
                    return InvokeResult.Success;

                var versioning = await _client.GetVersioningAsync(new GetVersioningArgs().WithBucket(containerName)).ConfigureAwait(false);
                if (versioning != null && !String.IsNullOrEmpty(versioning.Status) && versioning.Status != "Off")
                    return InvokeResult.FromError("Container retention requires an unversioned bucket.");

                var days = (int)retention.Value.TotalDays;
                var current = await ReadLifecycleAsync(containerName).ConfigureAwait(false);
                if (current?.Rules?.Count > 0)
                    return MatchesRetention(current, days) ? InvokeResult.Success :
                        InvokeResult.FromError("Container already has a different lifecycle policy; no policy was modified.");

                var desired = CreateRetention(days);
                await _client.SetBucketLifecycleAsync(new SetBucketLifecycleArgs()
                    .WithBucket(containerName).WithLifecycleConfiguration(desired)).ConfigureAwait(false);

                var verified = await ReadLifecycleAsync(containerName).ConfigureAwait(false);
                return MatchesRetention(verified, days) ? InvokeResult.Success :
                    InvokeResult.FromError("Container lifecycle policy could not be verified.");
            }
            catch (Exception ex)
            {
                _logger.AddException(this.Tag(), ex, containerName.ToKVP("containerName"));
                return InvokeResult.FromError("Container provisioning or retention verification failed: " + ex.GetType().Name);
            }
        }

        private async Task<LifecycleConfiguration> ReadLifecycleAsync(string containerName)
        {
            try
            {
                return await _client.GetBucketLifecycleAsync(new GetBucketLifecycleArgs().WithBucket(containerName)).ConfigureAwait(false);
            }
            catch (MinioException ex) when (ex.Response?.Code == "NoSuchLifecycleConfiguration")
            {
                return null;
            }
        }

        internal static bool IsSupportedRetention(TimeSpan retention) =>
            retention >= TimeSpan.FromDays(1) && retention.Ticks % TimeSpan.TicksPerDay == 0;

        internal static LifecycleConfiguration CreateRetention(int days) =>
            new LifecycleConfiguration(new List<LifecycleRule>
            {
                new LifecycleRule
                {
                    ID = RetentionRuleId,
                    Status = LifecycleRule.LifecycleRuleStatusEnabled,
                    Filter = new RuleFilter { Prefix = String.Empty },
                    Expiration = new Expiration { Days = days }
                }
            });

        internal static bool MatchesRetention(LifecycleConfiguration configuration, int days)
        {
            if (configuration?.Rules?.Count != 1)
                return false;

            var rule = configuration.Rules[0];
            return rule.Status == LifecycleRule.LifecycleRuleStatusEnabled &&
                rule.Expiration?.Days == days && String.IsNullOrEmpty(rule.Expiration.ExpiryDate) &&
                rule.Expiration.ExpiredObjectDeleteMarker != true &&
                String.IsNullOrEmpty(rule.Filter?.Prefix) && rule.Filter?.Tag == null &&
                rule.Filter?.TheAndOperator == null &&
                rule.TransitionObject == null && rule.NoncurrentVersionExpirationObject == null &&
                rule.NoncurrentVersionTransitionObject == null && rule.AbortIncompleteMultipartUploadObject == null;
        }

        public async Task<InvokeResult<Uri>> AddFileAsync(string containerName, string fileName, byte[] data, string contentType = "application/octet-stream", string cacheControl = null, bool rejectUpdates = false)
        {
            ValidateFileArguments(containerName, fileName);
            if (data == null) throw new ArgumentNullException(nameof(data));

            fileName = NormalizeObjectName(fileName);

            var sw = Stopwatch.StartNew();
            if (DiagnosticsEnabled) _logger.AddCustomEvent(LogLevel.Verbose, RuntimeControlCatalog.S3FileStorageDiagnostics, $"{this.Tag()} - uploading file to S3 storage", fileName.ToKVP("fileName"), containerName.ToKVP("containerName"));

            for (var retryCount = 1; retryCount <= NumberRetries; retryCount++)
            {
                try
                {
                    await EnsureBucketExistsAsync(containerName);

                    using (var stream = new MemoryStream(data, false))
                    {
                        var args = new PutObjectArgs()
                            .WithBucket(containerName)
                            .WithObject(fileName)
                            .WithStreamData(stream)
                            .WithObjectSize(data.LongLength)
                            .WithContentType(contentType);

                        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        if (!String.IsNullOrWhiteSpace(cacheControl))
                            headers["Cache-Control"] = cacheControl;

                        if (rejectUpdates)
                            headers["If-None-Match"] = "*";

                        if (headers.Count > 0)
                            args = args.WithHeaders(headers);

                        await _client.PutObjectAsync(args);
                    }

                    if (DiagnosticsEnabled) _logger.AddCustomEvent(LogLevel.Verbose, RuntimeControlCatalog.S3FileStorageDiagnostics, $"{this.Tag()} - uploaded file to S3 storage",
                        sw.Elapsed.TotalMilliseconds.ToString().ToKVP("ms"),
                        containerName.ToKVP("containerName"),
                        fileName.ToKVP("fileName"));

                    return InvokeResult<Uri>.Create(BuildObjectUri(containerName, fileName));
                }
                catch (Exception ex)
                {
                    if (!ShouldRetry(ex) || retryCount == NumberRetries)
                    {
                        _logger.AddException(this.Tag(), ex,
                            containerName.ToKVP("containerName"),
                            fileName.ToKVP("fileName"));
                        var exceptionResult = InvokeResult.FromException("[S3CloudFileStorageClient__AddFileAsync]", ex);
                        return InvokeResult<Uri>.FromInvokeResult(exceptionResult);
                    }

                    var delayMs = GetRetryDelayMilliseconds(retryCount);
                    LogRetry("retry S3 upload", ex, containerName, fileName, retryCount, delayMs);
                    await Task.Delay(delayMs);
                }
            }

            return InvokeResult<Uri>.FromError("Could not upload file");
        }

        public Task<InvokeResult<Uri>> UpdateFileAsync(string containerName, string fileName, string data, string contentType = "text/plain", string cacheControl = null)
        {
            return AddFileAsync(containerName, fileName, data, contentType, cacheControl);
        }

        public Task<InvokeResult<Uri>> AddFileAsync(string containerName, string fileName, string data, string contentType = "text/plain", string cacheControl = null)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            return AddFileAsync(containerName, fileName, Encoding.UTF8.GetBytes(data), contentType, cacheControl);
        }

        public Task<InvokeResult<byte[]>> GetFileAsync(string containerName, string fileName)
            => ReadFileCoreAsync(containerName, fileName, true);

        public Task<InvokeResult<byte[]>> ReadExistingFileAsync(string containerName, string fileName)
            => ReadFileCoreAsync(containerName, fileName, false);

        private async Task<InvokeResult<byte[]>> ReadFileCoreAsync(string containerName, string fileName, bool provisionContainer)
        {
            ValidateFileArguments(containerName, fileName);
            fileName = NormalizeObjectName(fileName);

            for (var retryCount = 1; retryCount <= NumberRetries; retryCount++)
            {
                try
                {
                    if (provisionContainer) await EnsureBucketExistsAsync(containerName);
                    if (DiagnosticsEnabled) _logger.AddCustomEvent(LogLevel.Verbose, RuntimeControlCatalog.S3FileStorageDiagnostics, $"{this.Tag()} - getting S3 object", containerName.ToKVP("containerName"), fileName.ToKVP("fileName"));

                    using (var output = new MemoryStream())
                    {
                        var args = new GetObjectArgs()
                            .WithBucket(containerName)
                            .WithObject(fileName)
                            .WithCallbackStream(async (stream, cancellationToken) =>
                            {
                                await stream.CopyToAsync(output, 81920, cancellationToken);
                            });

                        await _client.GetObjectAsync(args);

                        if (DiagnosticsEnabled) _logger.AddCustomEvent(LogLevel.Verbose, RuntimeControlCatalog.S3FileStorageDiagnostics, $"{this.Tag()} - got S3 object", containerName.ToKVP("containerName"), fileName.ToKVP("fileName"));
                        return InvokeResult<byte[]>.Create(output.ToArray());
                    }
                }
                catch (Exception ex)
                {
                    if (!ShouldRetry(ex) || retryCount == NumberRetries)
                    {
                        _logger.AddException(this.Tag(), ex,
                            containerName.ToKVP("containerName"),
                            fileName.ToKVP("fileName"));
                        return InvokeResult<byte[]>.FromException("S3CloudFileStorageClient_GetFileAsync", ex);
                    }

                    var delayMs = GetRetryDelayMilliseconds(retryCount);
                    LogRetry("retry S3 get", ex, containerName, fileName, retryCount, delayMs);
                    await Task.Delay(delayMs);
                }
            }

            return InvokeResult<byte[]>.FromError("Could not retrieve file");
        }

        public Task<InvokeResult<Uri>> CreateReadUrlAsync(string containerName, string fileName, TimeSpan validFor)
        {
            return CreateReadUrlAsync(containerName, fileName, validFor, CloudStorageUrlScope.Public);
        }

        public async Task<InvokeResult<Uri>> CreateReadUrlAsync(string containerName, string fileName, TimeSpan validFor, CloudStorageUrlScope scope)
        {
            ValidateFileArguments(containerName, fileName);
            fileName = NormalizeObjectName(fileName);

            if (validFor <= TimeSpan.Zero)
                return InvokeResult<Uri>.FromError("Signed read URL lifetime must be greater than zero.");

            var expirySeconds = (long)Math.Ceiling(validFor.TotalSeconds);
            if (expirySeconds > MaxPresignedUrlLifetimeSeconds)
                return InvokeResult<Uri>.FromError("S3 signed read URLs cannot be valid for more than seven days.");

            for (var retryCount = 1; retryCount <= NumberRetries; retryCount++)
            {
                try
                {
                    await _client.StatObjectAsync(new StatObjectArgs()
                        .WithBucket(containerName)
                        .WithObject(fileName));

                    var urlClient = scope == CloudStorageUrlScope.Internal ? _client : _readUrlClient;
                    var signedUrl = await urlClient.PresignedGetObjectAsync(new PresignedGetObjectArgs()
                        .WithBucket(containerName)
                        .WithObject(fileName)
                        .WithExpiry((int)expirySeconds));

                    if (!Uri.TryCreate(signedUrl, UriKind.Absolute, out var uri))
                        return InvokeResult<Uri>.FromError("S3 client returned an invalid signed read URL.");

                    return InvokeResult<Uri>.Create(uri);
                }
                catch (Exception ex)
                {
                    if (!ShouldRetry(ex) || retryCount == NumberRetries)
                    {
                        _logger.AddException(this.Tag(), ex,
                            containerName.ToKVP("containerName"),
                            fileName.ToKVP("fileName"));
                        return InvokeResult<Uri>.FromException("[S3CloudFileStorageClient__CreateReadUrlAsync]", ex);
                    }

                    var delayMs = GetRetryDelayMilliseconds(retryCount);
                    LogRetry("retry S3 read URL", ex, containerName, fileName, retryCount, delayMs);
                    await Task.Delay(delayMs);
                }
            }

            return InvokeResult<Uri>.FromError("Could not create S3 read URL");
        }


        public Task<InvokeResult<Uri>> CreateWriteUrlAsync(string containerName, string fileName, string contentType, TimeSpan validFor)
        {
            return CreateWriteUrlAsync(containerName, fileName, contentType, validFor, CloudStorageUrlScope.Public);
        }

        public async Task<InvokeResult<Uri>> CreateWriteUrlAsync(string containerName, string fileName, string contentType, TimeSpan validFor, CloudStorageUrlScope scope)
        {
            ValidateFileArguments(containerName, fileName);
            fileName = NormalizeObjectName(fileName);

            if (validFor <= TimeSpan.Zero)
                return InvokeResult<Uri>.FromError("Signed write URL lifetime must be greater than zero.");

            var expirySeconds = (long)Math.Ceiling(validFor.TotalSeconds);
            if (expirySeconds > MaxPresignedUrlLifetimeSeconds)
                return InvokeResult<Uri>.FromError("S3 signed write URLs cannot be valid for more than seven days.");

            try
            {
                await EnsureBucketExistsAsync(containerName);

                var urlClient = scope == CloudStorageUrlScope.Internal ? _client : _readUrlClient;
                var signedUrl = await urlClient.PresignedPutObjectAsync(new PresignedPutObjectArgs()
                    .WithBucket(containerName)
                    .WithObject(fileName)
                    .WithExpiry((int)expirySeconds));

                if (!Uri.TryCreate(signedUrl, UriKind.Absolute, out var uri))
                    return InvokeResult<Uri>.FromError("S3 client returned an invalid signed write URL.");

                return InvokeResult<Uri>.Create(uri);
            }
            catch (Exception ex)
            {
                _logger.AddException(this.Tag(), ex,
                    containerName.ToKVP("containerName"),
                    fileName.ToKVP("fileName"),
                    contentType.ToKVP("contentType"));

                return InvokeResult<Uri>.FromException("[S3CloudFileStorageClient__CreateWriteUrlAsync]", ex);
            }
        }


        public async Task<InvokeResult> DeleteFileAsync(string containerName, string fileName)
        {
            ValidateFileArguments(containerName, fileName);
            fileName = NormalizeObjectName(fileName);

            for (var retryCount = 1; retryCount <= NumberRetries; retryCount++)
            {
                try
                {
                    await EnsureBucketExistsAsync(containerName);
                    var sw = Stopwatch.StartNew();
                    if (DiagnosticsEnabled) _logger.AddCustomEvent(LogLevel.Verbose, RuntimeControlCatalog.S3FileStorageDiagnostics, $"{this.Tag()} - deleting S3 object", containerName.ToKVP("containerName"), fileName.ToKVP("fileName"));

                    var args = new RemoveObjectArgs()
                        .WithBucket(containerName)
                        .WithObject(fileName);

                    await _client.RemoveObjectAsync(args);

                    if (DiagnosticsEnabled) _logger.AddCustomEvent(LogLevel.Verbose, RuntimeControlCatalog.S3FileStorageDiagnostics, $"{this.Tag()} - deleted S3 object",
                        sw.Elapsed.TotalMilliseconds.ToString().ToKVP("ms"),
                        containerName.ToKVP("containerName"),
                        fileName.ToKVP("fileName"));
                    return InvokeResult.Success;
                }
                catch (Exception ex)
                {
                    if (!ShouldRetry(ex) || retryCount == NumberRetries)
                    {
                        _logger.AddException(this.Tag(), ex,
                            containerName.ToKVP("containerName"),
                            fileName.ToKVP("fileName"));
                        return InvokeResult.FromException("[S3CloudFileStorageClient__DeleteFileAsync]", ex);
                    }

                    var delayMs = GetRetryDelayMilliseconds(retryCount);
                    LogRetry("retry S3 delete", ex, containerName, fileName, retryCount, delayMs);
                    await Task.Delay(delayMs);
                }
            }

            return InvokeResult.FromError("Could not delete file");
        }

        private IMinioClient BuildClient(string host, int port, bool useTls)
        {
            IMinioClient builder = new MinioClient();
            var isDefaultPort = (useTls && port == 443) || (!useTls && port == 80);

            builder = isDefaultPort ? builder.WithEndpoint(host) : builder.WithEndpoint(host, port);

            builder = builder.WithCredentials(_settings.AccessKey, _settings.SecretKey).WithSSL(useTls);

            if (!String.IsNullOrWhiteSpace(_settings.Region))
                builder = builder.WithRegion(_settings.Region);

            return builder.Build();
        }

        private async Task EnsureBucketExistsAsync(string bucketName)
        {
            var existsArgs = new BucketExistsArgs().WithBucket(bucketName);
            if (await _client.BucketExistsAsync(existsArgs)) return;

            try
            {
                var makeBucketArgs = new MakeBucketArgs().WithBucket(bucketName);
                if (!String.IsNullOrWhiteSpace(_settings.Region))
                    makeBucketArgs = makeBucketArgs.WithLocation(_settings.Region);

                await _client.MakeBucketAsync(makeBucketArgs);
            }
            catch
            {
                // Bucket creation is idempotent at the storage-contract level. If another caller
                // created it between the existence check and MakeBucketAsync, continue normally.
                if (await _client.BucketExistsAsync(new BucketExistsArgs().WithBucket(bucketName))) return;
                throw;
            }
        }

        private Uri BuildObjectUri(string bucketName, string objectName)
        {
            var scheme = _settings.UseTls ? "https" : "http";
            var port = (_settings.UseTls && _settings.Port == 443) || (!_settings.UseTls && _settings.Port == 80)
                ? String.Empty
                : $":{_settings.Port}";
            var escapedPath = String.Join("/", objectName.Split('/').Select(Uri.EscapeDataString));
            return new Uri($"{scheme}://{_settings.Host}{port}/{Uri.EscapeDataString(bucketName)}/{escapedPath}");
        }

        private static bool ShouldRetry(Exception ex)
        {
            // Fail fast only for errors that are clearly configuration/auth/request problems.
            // Unknown MinIO/S3 failures continue to retry so provider-specific transient failures
            // do not accidentally become less resilient as the S3 implementation evolves.
            return !NonRetryableExceptionTypes.Contains(ex.GetType().Name);
        }

        private static int GetRetryDelayMilliseconds(int retryCount)
        {
            var exponent = Math.Min(Math.Max(retryCount - 1, 0), 3);
            var delay = RetryBaseDelayMilliseconds * (1 << exponent);
            int jitter;
            lock (RetryRandomSync)
            {
                jitter = RetryRandom.Next(0, RetryJitterMilliseconds + 1);
            }

            return delay + jitter;
        }

        private void LogRetry(string message, Exception ex, string containerName, string fileName, int retryCount, int delayMs)
        {
            _logger.AddCustomEvent(
                LagoVista.Core.PlatformSupport.LogLevel.Warning,
                this.Tag(),
                message,
                fileName.ToKVP("fileName"),
                containerName.ToKVP("containerName"),
                ex.Message.ToKVP("exceptionMessage"),
                ex.GetType().Name.ToKVP("exceptionType"),
                retryCount.ToString().ToKVP("retryCount"),
                delayMs.ToString().ToKVP("retryDelayMs"));
        }

        private static void ValidateFileArguments(string containerName, string fileName)
        {
            if (String.IsNullOrEmpty(fileName)) throw new ArgumentNullException(nameof(fileName));
            if (String.IsNullOrEmpty(containerName)) throw new ArgumentNullException(nameof(containerName));
        }

        private static string NormalizeObjectName(string fileName)
        {
            return fileName.StartsWith("/", StringComparison.Ordinal) ? fileName.TrimStart('/') : fileName;
        }
    }
}
