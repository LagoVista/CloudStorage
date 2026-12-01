using LagoVista.CloudStorage.Storage.StorageProviders.File;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Minio.DataModel.ILM;
using System;

namespace LagoVista.StorageProvider.Tests.S3
{
    [TestClass]
    public sealed class S3ContainerRetentionTests
    {
        [TestMethod]
        public void WholePositiveDaysOnly()
        {
            Assert.IsFalse(S3CloudFileStorageClient.IsSupportedRetention(TimeSpan.Zero));
            Assert.IsFalse(S3CloudFileStorageClient.IsSupportedRetention(TimeSpan.FromDays(-1)));
            Assert.IsFalse(S3CloudFileStorageClient.IsSupportedRetention(TimeSpan.FromHours(12)));
            Assert.IsFalse(S3CloudFileStorageClient.IsSupportedRetention(TimeSpan.FromHours(25)));
            Assert.IsTrue(S3CloudFileStorageClient.IsSupportedRetention(TimeSpan.FromDays(7)));
        }

        [TestMethod]
        public void MatchingPolicyMustCoverEntireBucketAndOnlyRequestedExpiration()
        {
            var policy = S3CloudFileStorageClient.CreateRetention(7);
            Assert.IsTrue(S3CloudFileStorageClient.MatchesRetention(policy, 7));
            Assert.IsFalse(S3CloudFileStorageClient.MatchesRetention(policy, 8));
            Assert.IsFalse(S3CloudFileStorageClient.MatchesRetention(null, 7));
            policy.Rules[0].Filter.Prefix = "partial/";
            Assert.IsFalse(S3CloudFileStorageClient.MatchesRetention(policy, 7));
            policy.Rules[0].Filter.Prefix = String.Empty;
            policy.Rules[0].Status = LifecycleRule.LifecycleRuleStatusDisabled;
            Assert.IsFalse(S3CloudFileStorageClient.MatchesRetention(policy, 7));
            policy.Rules[0].Status = LifecycleRule.LifecycleRuleStatusEnabled;
            policy.Rules.Add(new LifecycleRule());
            Assert.IsFalse(S3CloudFileStorageClient.MatchesRetention(policy, 7));
        }
    }
}
