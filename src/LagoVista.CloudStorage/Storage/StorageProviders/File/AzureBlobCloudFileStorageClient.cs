using Azure.Storage.Blobs;
using Azure.Storage.Sas;
using LagoVista.CloudStorage.Interfaces;
using LagoVista.Core.Validation;
using LagoVista.IoT.Logging.Loggers;
using System;
using System.Threading.Tasks;

namespace LagoVista.CloudStorage.Storage.StorageProviders.File
{
    /// <summary>
    /// Azure Blob Storage implementation of the provider-neutral cloud file storage contract.
    ///
    /// This adapter intentionally delegates normal file operations to the existing CloudFileStorage
    /// implementation while exposing provider-neutral temporary read URLs for migration parity.
    /// </summary>
    public class AzureBlobCloudFileStorageClient : CloudFileStorage, ICloudFileStorageClient
    {
        private string _accountId;
        private string _accessKey;

        public AzureBlobCloudFileStorageClient(string accountId, string accessKey, string containerName, IAdminLogger adminLogger)
            : base(accountId, accessKey, containerName, adminLogger)
        {
            _accountId = accountId;
            _accessKey = accessKey;
        }

        public AzureBlobCloudFileStorageClient(string accountId, string accessKey, IAdminLogger adminLogger)
            : base(accountId, accessKey, adminLogger)
        {
            _accountId = accountId;
            _accessKey = accessKey;
        }

        public AzureBlobCloudFileStorageClient(IAdminLogger adminLogger)
            : base(adminLogger)
        {
        }

        public new void InitConnectionSettings(string accountId, string accessKey)
        {
            base.InitConnectionSettings(accountId, accessKey);
            _accountId = accountId;
            _accessKey = accessKey;
        }

        public async Task<InvokeResult> EnsureContainerAsync(string containerName, TimeSpan? retention = null)
        {
            if (String.IsNullOrWhiteSpace(containerName)) throw new ArgumentNullException(nameof(containerName));
            if (retention.HasValue)
                return InvokeResult.FromError("Azure container lifecycle provisioning is not supported by this file storage provider.");
            if (String.IsNullOrWhiteSpace(_accountId) || String.IsNullOrWhiteSpace(_accessKey))
                return InvokeResult.FromError("Azure storage connection settings are required to provision a container.");

            try
            {
                var connectionString = $"DefaultEndpointsProtocol=https;AccountName={_accountId};AccountKey={_accessKey}";
                var serviceClient = new BlobServiceClient(connectionString);
                await serviceClient.GetBlobContainerClient(containerName).CreateIfNotExistsAsync().ConfigureAwait(false);
                return InvokeResult.Success;
            }
            catch (Exception ex)
            {
                return InvokeResult.FromError("Container provisioning failed: " + ex.GetType().Name);
            }
        }

        public Task<InvokeResult<Uri>> CreateWriteUrlAsync(string containerName, string fileName, string contentType, TimeSpan validFor, CloudStorageUrlScope scope)
        {
            return CreateWriteUrlAsync(containerName, fileName, contentType, validFor);
        }

        public async Task<InvokeResult<Uri>> CreateWriteUrlAsync(string containerName, string fileName, string contentType, TimeSpan validFor)
        {
            if (String.IsNullOrWhiteSpace(containerName)) throw new ArgumentNullException(nameof(containerName));
            if (String.IsNullOrWhiteSpace(fileName)) throw new ArgumentNullException(nameof(fileName));
            if (String.IsNullOrWhiteSpace(_accountId) || String.IsNullOrWhiteSpace(_accessKey))
                return InvokeResult<Uri>.FromError("Azure storage connection settings are required to create a temporary write URL.");
            if (validFor <= TimeSpan.Zero)
                return InvokeResult<Uri>.FromError("Signed write URL lifetime must be greater than zero.");

            fileName = fileName.TrimStart('/');

            try
            {
                var connectionString = $"DefaultEndpointsProtocol=https;AccountName={_accountId};AccountKey={_accessKey}";
                var serviceClient = new BlobServiceClient(connectionString);
                var containerClient = serviceClient.GetBlobContainerClient(containerName);
                await containerClient.CreateIfNotExistsAsync();
                var blobClient = containerClient.GetBlobClient(fileName);

                if (!blobClient.CanGenerateSasUri)
                    return InvokeResult<Uri>.FromError($"Azure storage client cannot generate a signed write URL for '{fileName}'.");

                var sasBuilder = new BlobSasBuilder
                {
                    BlobContainerName = containerName,
                    BlobName = fileName,
                    Resource = "b",
                    StartsOn = DateTimeOffset.UtcNow.AddMinutes(-5),
                    ExpiresOn = DateTimeOffset.UtcNow.Add(validFor),
                    ContentType = contentType
                };
                sasBuilder.SetPermissions(BlobSasPermissions.Create | BlobSasPermissions.Write);

                return InvokeResult<Uri>.Create(blobClient.GenerateSasUri(sasBuilder));
            }
            catch (Exception ex)
            {
                return InvokeResult<Uri>.FromException("[AzureBlobCloudFileStorageClient__CreateWriteUrlAsync]", ex);
            }
        }

        public Task<InvokeResult<Uri>> CreateReadUrlAsync(string containerName, string fileName, TimeSpan validFor, CloudStorageUrlScope scope)
        {
            return CreateReadUrlAsync(containerName, fileName, validFor);
        }

        public async Task<InvokeResult<Uri>> CreateReadUrlAsync(string containerName, string fileName, TimeSpan validFor)
        {
            if (String.IsNullOrWhiteSpace(containerName)) throw new ArgumentNullException(nameof(containerName));
            if (String.IsNullOrWhiteSpace(fileName)) throw new ArgumentNullException(nameof(fileName));
            if (String.IsNullOrWhiteSpace(_accountId) || String.IsNullOrWhiteSpace(_accessKey))
                return InvokeResult<Uri>.FromError("Azure storage connection settings are required to create a temporary read URL.");
            if (validFor <= TimeSpan.Zero)
                return InvokeResult<Uri>.FromError("Signed read URL lifetime must be greater than zero.");

            fileName = fileName.TrimStart('/');

            try
            {
                var connectionString = $"DefaultEndpointsProtocol=https;AccountName={_accountId};AccountKey={_accessKey}";
                var serviceClient = new BlobServiceClient(connectionString);
                var containerClient = serviceClient.GetBlobContainerClient(containerName);
                var blobClient = containerClient.GetBlobClient(fileName);

                var exists = await blobClient.ExistsAsync();
                if (!exists.Value)
                    return InvokeResult<Uri>.FromError($"Could not find file '{fileName}' in container '{containerName}'.");

                if (!blobClient.CanGenerateSasUri)
                    return InvokeResult<Uri>.FromError($"Azure storage client cannot generate a signed read URL for '{fileName}'.");

                var sasBuilder = new BlobSasBuilder
                {
                    BlobContainerName = containerName,
                    BlobName = fileName,
                    Resource = "b",
                    StartsOn = DateTimeOffset.UtcNow.AddMinutes(-5),
                    ExpiresOn = DateTimeOffset.UtcNow.Add(validFor)
                };
                sasBuilder.SetPermissions(BlobSasPermissions.Read);

                return InvokeResult<Uri>.Create(blobClient.GenerateSasUri(sasBuilder));
            }
            catch (Exception ex)
            {
                return InvokeResult<Uri>.FromException("[AzureBlobCloudFileStorageClient__CreateReadUrlAsync]", ex);
            }
        }
    }
}
