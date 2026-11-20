using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AElf.Kernel.SmartContract.Infrastructure;
using AElf.Types;
using Google.Protobuf.Reflection;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Xunit;

namespace AElf.Kernel.SmartContract.Application;

public class ContractQueryHandlingTests
{
    [Fact]
    public async Task Descriptor_Query_Preserves_Deferred_Enumeration_And_Error_Timing()
    {
        var enumerated = false;
        var failure = new InvalidOperationException("deferred descriptor failure");
        IEnumerable<FileDescriptor> Descriptors()
        {
            enumerated = true;
            yield return Transaction.Descriptor.File;
            throw failure;
        }

        var executive = new Mock<IExecutive>(MockBehavior.Strict);
        executive.Setup(e => e.GetFileDescriptors()).Returns(Descriptors());
        var executives = new Mock<ISmartContractExecutiveService>();
        executives.Setup(s => s.GetExecutiveAsync(It.IsAny<IChainContext>(), It.IsAny<Address>()))
            .ReturnsAsync(executive.Object);
        executives.Setup(s => s.PutExecutiveAsync(It.IsAny<IChainContext>(), It.IsAny<Address>(), executive.Object))
            .Returns(Task.CompletedTask);
        var service = new TransactionReadOnlyExecutionService(executives.Object,
            Mock.Of<ITransactionContextFactory>(), new SyntheticTransactionExecutionProvider());

        var descriptors = await service.GetFileDescriptorsAsync(new ChainContext(), SampleAddress.AddressList[0]);
        enumerated.ShouldBeFalse();
        executives.Verify(s => s.PutExecutiveAsync(It.IsAny<IChainContext>(), It.IsAny<Address>(), executive.Object), Times.Once);
        Should.Throw<InvalidOperationException>(() => descriptors.ToArray()).ShouldBeSameAs(failure);
        enumerated.ShouldBeTrue();
        executive.Verify(e => e.ApplyAsync(It.IsAny<ITransactionContext>()), Times.Never);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Descriptor_Query_Acquires_And_Returns_Executive_Without_Applying_Method(bool files, bool invalidAddress)
    {
        var address = invalidAddress ? new Address() :
            Address.FromBase58("tHjyUJyDGoipsHXDV4WsV7KT8mwqZus4CxTb2Vb2G7VePef7g");
        var executive = new Mock<IExecutive>(MockBehavior.Strict);
        executive.Setup(e => e.GetFileDescriptorSet()).Returns(new byte[] { 0 });
        executive.Setup(e => e.GetFileDescriptors()).Returns(new[] { Transaction.Descriptor.File });
        var executiveService = new Mock<ISmartContractExecutiveService>();
        executiveService.Setup(s => s.GetExecutiveAsync(It.IsAny<IChainContext>(), address))
            .ReturnsAsync(executive.Object);
        executiveService.Setup(s => s.PutExecutiveAsync(It.IsAny<IChainContext>(), address, executive.Object))
            .Returns(Task.CompletedTask);
        var service = new TransactionReadOnlyExecutionService(executiveService.Object,
            Mock.Of<ITransactionContextFactory>(), new SyntheticTransactionExecutionProvider());
        var logger = new Mock<ILogger<TransactionReadOnlyExecutionService>>();
        service.Logger = logger.Object;
        var chain = new ChainContext { BlockHash = Hash.Empty, BlockHeight = 5 };
        // Reuse the same executive; returning it to the pool does not imply no initialization occurred.
        for (var i = 0; i < 2; i++)
        {
            if (files)
                (await service.GetFileDescriptorsAsync(chain, address)).ShouldNotBeEmpty();
            else
                (await service.GetFileDescriptorSetAsync(chain, address)).ShouldBe(new byte[] { 0 });
        }
        executive.Verify(e => e.ApplyAsync(It.IsAny<ITransactionContext>()), Times.Never);
        executiveService.Verify(s => s.GetExecutiveAsync(chain, address), Times.Exactly(2));
        executiveService.Verify(s => s.PutExecutiveAsync(chain, address, executive.Object), Times.Exactly(2));
        var logs = logger.Invocations.Where(i => i.Method.Name == nameof(ILogger.Log)).ToList();
        logs.Count(l => (LogLevel)l.Arguments[0] == LogLevel.Information &&
            l.Arguments[2].ToString().Contains("through executive")).ShouldBe(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_Executive_Acquisition_Preserves_Original_Exception(bool invalidAddress)
    {
        var originalException = new InvalidOperationException("internal acquisition failure", new Exception("inner diagnostic"));
        var executiveService = new Mock<ISmartContractExecutiveService>();
        executiveService.Setup(s => s.GetExecutiveAsync(It.IsAny<IChainContext>(), It.IsAny<Address>()))
            .ThrowsAsync(originalException);
        var service = new TransactionReadOnlyExecutionService(executiveService.Object,
            Mock.Of<ITransactionContextFactory>(), new SyntheticTransactionExecutionProvider());
        var logger = new Mock<ILogger<TransactionReadOnlyExecutionService>>();
        service.Logger = logger.Object;
        var exception = await Should.ThrowAsync<InvalidOperationException>(() => service.GetFileDescriptorSetAsync(
            new ChainContext { BlockHash = Hash.Empty, BlockHeight = 5 },
            invalidAddress ? new Address() : SampleAddress.AddressList[0]));
        exception.ShouldBeSameAs(originalException);
        executiveService.Verify(s => s.PutExecutiveAsync(It.IsAny<IChainContext>(), It.IsAny<Address>(),
            It.IsAny<IExecutive>()), Times.Never);
    }
}
