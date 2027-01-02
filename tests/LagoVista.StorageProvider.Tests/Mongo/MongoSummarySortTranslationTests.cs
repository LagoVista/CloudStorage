using LagoVista.CloudStorage.Storage.StorageProviders.Mongo;
using LagoVista.StorageProvider.Tests.DocumentStorage;
using LagoVista.Core.Models.UIMetaData;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace LagoVista.StorageProvider.Tests.Mongo
{
    [TestClass]
    [TestCategory("Mongo")]
    public sealed class MongoSummarySortTranslationTests
    {
        [TestMethod]
        public void UtcTimestampImplicitStringConversion_SortsSerializedFieldDescending()
        {
            MongoBsonSerialization.Configure();

            // Mirrors DdrRepo's qry => qry.LastUpdatedDate expression.
            var sort = MongoDocumentStorageClient.CreateSummarySortDefinition<ContractSummaryEntity>(
                entity => entity.LastUpdatedDate, descending: true);

            var rendered = sort.Render(new RenderArgs<ContractSummaryEntity>(
                BsonSerializer.LookupSerializer<ContractSummaryEntity>(),
                BsonSerializer.SerializerRegistry));

            Assert.AreEqual(1, rendered.ElementCount);
            Assert.AreEqual(-1, rendered["LastUpdatedDate"].AsInt32);
        }

        [DataTestMethod]
        [DataRow(false, 1)]
        [DataRow(true, -1)]
        public void NormalizedIdImplicitStringConversion_SortsMongoIdentity(bool descending, int direction)
        {
            MongoBsonSerialization.Configure();

            // Mirrors MediaServicesRepo.GetImmediateChildrenAsync.
            var sort = MongoDocumentStorageClient.CreateSummarySortDefinition<ContractSummaryEntity>(
                entity => entity.Id, descending);

            var rendered = sort.Render(new RenderArgs<ContractSummaryEntity>(
                BsonSerializer.LookupSerializer<ContractSummaryEntity>(),
                BsonSerializer.SerializerRegistry));

            Assert.AreEqual(1, rendered.ElementCount);
            Assert.AreEqual(direction, rendered["_id"].AsInt32);
        }

        [TestMethod]
        public void SummarySearch_IsCaseInsensitiveAndLiteral()
        {
            MongoBsonSerialization.Configure();
            var filter = MongoDocumentStorageClient.CreateSummarySearchFilter<ContractSummaryEntity>("Brand [A].*");
            var rendered = filter.Render(new RenderArgs<ContractSummaryEntity>(
                BsonSerializer.LookupSerializer<ContractSummaryEntity>(), BsonSerializer.SerializerRegistry));
            var regex = rendered["Name"].AsBsonRegularExpression;
            Assert.AreEqual("i", regex.Options);
            Assert.IsTrue(Regex.IsMatch("My brand [a].* guide", regex.Pattern, RegexOptions.IgnoreCase));
            Assert.IsFalse(Regex.IsMatch("My brand Axyz guide", regex.Pattern, RegexOptions.IgnoreCase));
            Assert.IsFalse(Regex.IsMatch("Other guide", regex.Pattern, RegexOptions.IgnoreCase));
            Assert.IsNull(MongoDocumentStorageClient.CreateSummarySearchFilter<ContractSummaryEntity>("  "));
        }

        [DataTestMethod]
        [DataRow(false, 1)]
        [DataRow(true, -1)]
        public void StandardNameSort_OverridesDefault(bool descending, int direction)
        {
            MongoBsonSerialization.Configure();
            var sort = MongoDocumentStorageClient.ResolveSummarySortDefinition<ContractSummaryEntity>(
                entity => entity.LastUpdatedDate,
                new ListRequest { SortField = "name", SortDescending = descending }, false);
            var rendered = sort.Render(new RenderArgs<ContractSummaryEntity>(
                BsonSerializer.LookupSerializer<ContractSummaryEntity>(), BsonSerializer.SerializerRegistry));
            Assert.AreEqual(1, rendered.ElementCount);
            Assert.AreEqual(direction, rendered["Name"].AsInt32);
        }

        [TestMethod]
        public void SummarySort_PreservesDefaultAndExplicitOrder()
        {
            MongoBsonSerialization.Configure();
            var args = new RenderArgs<ContractSummaryEntity>(
                BsonSerializer.LookupSerializer<ContractSummaryEntity>(), BsonSerializer.SerializerRegistry);
            var defaultSort = MongoDocumentStorageClient.ResolveSummarySortDefinition<ContractSummaryEntity>(
                entity => entity.LastUpdatedDate, new ListRequest(), true);
            Assert.AreEqual(-1, defaultSort.Render(args)["LastUpdatedDate"].AsInt32);
            var explicitSort = MongoDocumentStorageClient.ResolveSummarySortDefinition<ContractSummaryEntity>(
                entity => entity.LastUpdatedDate,
                new ListRequest { OrderByDesc = OrderByTypes.LastUpdateDate, SortField = "name", SortDescending = false }, true);
            Assert.AreEqual(-1, explicitSort.Render(args)["LastUpdatedDate"].AsInt32);
            var directionOnly = MongoDocumentStorageClient.ResolveSummarySortDefinition<ContractSummaryEntity>(
                entity => entity.Name, new ListRequest { SortDescending = true }, false);
            Assert.AreEqual(-1, directionOnly.Render(args)["Name"].AsInt32);
        }

        [TestMethod]
        public void StringMemberSort_PreservesNormalAscendingField()
        {
            MongoBsonSerialization.Configure();

            var sort = MongoDocumentStorageClient.CreateSummarySortDefinition<ContractSummaryEntity>(
                entity => entity.Name, descending: false);

            var rendered = sort.Render(new RenderArgs<ContractSummaryEntity>(
                BsonSerializer.LookupSerializer<ContractSummaryEntity>(),
                BsonSerializer.SerializerRegistry));

            Assert.AreEqual(1, rendered.ElementCount);
            Assert.AreEqual(1, rendered["Name"].AsInt32);
        }
    }
}
