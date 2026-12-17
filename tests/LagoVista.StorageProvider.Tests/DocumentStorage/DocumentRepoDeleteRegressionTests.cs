using LagoVista.CloudStorage;
using LagoVista.CloudStorage.DocumentDB;
using LagoVista.CloudStorage.Interfaces;
using LagoVista.CloudStorage.Models;
using LagoVista.Core.Interfaces;
using LagoVista.Core.Models;
using LagoVista.IoT.Logging.Loggers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace LagoVista.StorageProvider.Tests.DocumentStorage
{
    [TestClass]
    public class DocumentRepoDeleteRegressionTests
    {
        private sealed class TestEntity : EntityBase { }

        private sealed class TestRepo : DocumentDBRepoBase<TestEntity>
        {
            public TestRepo(IDocumentCloudServices services) : base(services) { }
            public Task<OperationResponse<TestEntity>> DeleteAsync(string id) => DeleteDocumentAsync(id, false);
        }

        [TestMethod]
        public async Task OwnerlessRecordWithoutRegisteredReferencesRetainsLegacyCheckAndDeletes()
        {
            var entity = new TestEntity
            {
                Id = Guid.NewGuid().ToString("N").ToUpperInvariant(),
                Name = "Global record", Key = "global-record", OwnerOrganization = null
            };
            var (repo, client, dependencies) = CreateRepo(entity);

            await repo.DeleteAsync(entity.Id);

            dependencies.Verify(d => d.CheckForDependenciesAsync(entity), Times.Once);
            dependencies.Verify(d => d.CheckRegisteredReferencesAsync(It.IsAny<Type>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
            client.Verify(c => c.DeleteDocumentAsync<TestEntity>(entity.Id, null), Times.Once);
        }

        [TestMethod]
        public async Task OwnedRecordRetainsBothDependencyChecks()
        {
            var entity = new TestEntity
            {
                Id = Guid.NewGuid().ToString("N").ToUpperInvariant(),
                Name = "Owned record", Key = "owned-record",
                OwnerOrganization = EntityHeader.Create("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", "Organization")
            };
            var (repo, client, dependencies) = CreateRepo(entity);
            dependencies.Setup(d => d.CheckRegisteredReferencesAsync(typeof(TestEntity), entity.Id,
                entity.OwnerOrganization.Id, It.IsAny<CancellationToken>()))
                .ReturnsAsync(DependentObjectCheckResult.NotInUseResult());

            await repo.DeleteAsync(entity.Id);

            dependencies.Verify(d => d.CheckForDependenciesAsync(entity), Times.Once);
            dependencies.Verify(d => d.CheckRegisteredReferencesAsync(typeof(TestEntity), entity.Id,
                entity.OwnerOrganization.Id, It.IsAny<CancellationToken>()), Times.Once);
            client.Verify(c => c.DeleteDocumentAsync<TestEntity>(entity.Id, entity.OwnerOrganization.Id), Times.Once);
        }

        private static (TestRepo repo, Mock<IDocumentStorageClient> client, Mock<IDependencyManager> dependencies) CreateRepo(TestEntity entity)
        {
            var client = new Mock<IDocumentStorageClient>();
            client.SetupGet(c => c.DatabaseName).Returns("UnitTest");
            client.Setup(c => c.GetDocumentAsync<TestEntity>(entity.Id, It.IsAny<string>(), It.IsAny<bool>()))
                .ReturnsAsync(entity);
            client.Setup(c => c.DeleteDocumentAsync<TestEntity>(entity.Id, It.IsAny<string>()))
                .ReturnsAsync(new OperationResponse<TestEntity>(entity));
            var provider = new Mock<IDocumentStorageClientProvider>();
            provider.Setup(p => p.GetClient()).Returns(client.Object);
            var dependencies = new Mock<IDependencyManager>(MockBehavior.Strict);
            dependencies.Setup(d => d.CheckForDependenciesAsync(entity)).ReturnsAsync(DependentObjectCheckResult.NotInUseResult());
            var services = new Mock<IDocumentCloudServices>();
            services.SetupGet(s => s.AdminLogger).Returns(Mock.Of<IAdminLogger>());
            services.SetupGet(s => s.DependencyManager).Returns(dependencies.Object);
            services.SetupGet(s => s.DocumentStorageClientProvider).Returns(provider.Object);
            return (new TestRepo(services.Object), client, dependencies);
        }
    }
}
