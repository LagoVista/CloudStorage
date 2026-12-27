using LagoVista.Core.Validation;
using System;
using System.Threading.Tasks;

namespace LagoVista.CloudStorage.Interfaces
{
    public enum CloudStorageUrlScope
    {
        Public,
        Internal
    }

    public interface ICloudFileStorageClient
    {
        /// <summary>Ensure a container exists and, when requested, verify provider-enforced expiration of its objects.
        /// Null retention does not modify existing policies. Unsupported or conflicting retention must fail.
        /// Call before uploading to a dedicated temporary container, not for every file.</summary>
        Task<InvokeResult> EnsureContainerAsync(string containerName, TimeSpan? retention = null)
            => Task.FromResult(InvokeResult.FromError("Container provisioning or retention is not supported by this file storage provider."));

        Task<InvokeResult<Uri>> AddFileAsync(string containerName, string fileName, byte[] data, string contentType = "application/octet-stream", string cacheControl = null, bool rejectUpdates = false);

        Task<InvokeResult<Uri>> UpdateFileAsync(string containerName, string fileName, string data, string contentType = "text/plain", string cacheControl = null);

        Task<InvokeResult<Uri>> AddFileAsync(string containerName, string fileName, string data, string contentType = "text/plain", string cacheControl = null);

        Task<InvokeResult<byte[]>> GetFileAsync(string containerName, string fileName);

        // Read an existing object without provisioning its container. Unsupported providers fail explicitly.
        Task<InvokeResult<byte[]>> ReadExistingFileAsync(string containerName, string fileName)
            => Task.FromResult(InvokeResult<byte[]>.FromError("Read-only existing object access is not supported by this provider."));

        Task<InvokeResult<Uri>> CreateReadUrlAsync(string containerName, string fileName, TimeSpan validFor);

        Task<InvokeResult<Uri>> CreateReadUrlAsync(string containerName, string fileName, TimeSpan validFor, CloudStorageUrlScope scope);

        Task<InvokeResult<Uri>> CreateWriteUrlAsync(string containerName, string fileName, string contentType, TimeSpan validFor);

        Task<InvokeResult<Uri>> CreateWriteUrlAsync(string containerName, string fileName, string contentType, TimeSpan validFor, CloudStorageUrlScope scope);

        Task<InvokeResult> DeleteFileAsync(string containerName, string fileName);
    }
}
