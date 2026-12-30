using LagoVista.Core.Interfaces;
using LagoVista.Core.PlatformSupport;
using LagoVista.Relational;
using Microsoft.EntityFrameworkCore;
using Moq;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace Relational.Tests
{
    public class ClaimConcurrencyRetryTests
    {
        private sealed class Repo : RelationalBase<SimpleDataContext>
        {
            public Repo(ILogger logger)
                : base(Mock.Of<IDbContextFactory<SimpleDataContext>>(), logger, Mock.Of<ISecureStorage>()) { }

            public Task<int> Run(Func<Task<int>> work) =>
                RetryOnConcurrencyAsync(work, LogLevel.Verbose);
        }

        [Test]
        public async Task Recovered_Concurrency_Retries_Are_Verbose()
        {
            var logger = new Mock<ILogger>();
            var attempts = 0;
            var result = await new Repo(logger.Object).Run(() =>
                ++attempts == 1
                    ? Task.FromException<int>(new DbUpdateConcurrencyException("lost write"))
                    : Task.FromResult(42));

            Assert.That(result, Is.EqualTo(42));
            Assert.That(attempts, Is.EqualTo(2));
            logger.Verify(x => x.AddCustomEvent(LogLevel.Verbose, It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<System.Collections.Generic.KeyValuePair<string,string>[]>()), Times.Once());
            Assert.That(logger.Invocations.Any(x => x.Method.Name == "AddException"), Is.False);
        }

        [Test]
        public void Exhaustion_Propagates_To_Terminal_Logging_Boundary()
        {
            var logger = new Mock<ILogger>();
            var attempts = 0;
            Assert.ThrowsAsync<DbUpdateConcurrencyException>(async () =>
                await new Repo(logger.Object).Run(() =>
                {
                    attempts++;
                    return Task.FromException<int>(new DbUpdateConcurrencyException("still contended"));
                }));
            Assert.That(attempts, Is.EqualTo(3));
            Assert.That(logger.Invocations.Any(x => x.Method.Name == "AddException"), Is.False);
        }

        [Test]
        public void Unexpected_Failure_Is_Not_Retried()
        {
            var logger = new Mock<ILogger>();
            var attempts = 0;
            Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await new Repo(logger.Object).Run(() =>
                {
                    attempts++;
                    return Task.FromException<int>(new InvalidOperationException("database failure"));
                }));
            Assert.That(attempts, Is.EqualTo(1));
        }
    }
}
