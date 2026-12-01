# File storage retention

Applications can declare temporary container retention using `ICloudFileStorageClient.EnsureContainerAsync(containerName, TimeSpan.FromDays(7))`. Check the result before uploading. Null retention provisions the container without changing lifecycle configuration. Existing upload and signed URL calls are unchanged.

S3 accepts positive whole-day periods only. Use a dedicated unversioned private bucket; the lifecycle applies to every object in it. A matching existing rule is accepted, a conflicting or unrelated rule fails without rewriting the policy. A new lifecycle rule is read back before reporting success. The storage provider must support lifecycle and versioning APIs and the credentials must permit their use. Azure lifecycle provisioning is not implemented; a retention request explicitly fails rather than retaining data indefinitely.

Call at application initialization or once per initialized storage client, not on every upload. A caller must not proceed with temporary uploads when provisioning fails. Do not apply this to durable or shared buckets. Object deletion and physical space reclamation follow provider scheduling; signed URL expiry is unrelated. Verify lifecycle enforcement and reclamation on the deployed SeaweedFS version before commissioning. No cluster settings were changed by this source change.

Unit tests verify retention shape; the S3 integration test verifies provider policy creation, readback, repetition and conflict refusal in a dedicated test bucket. Actual age-based deletion requires a separate provider-side lifecycle proof.
