using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AElf.Kernel.SmartContract.Infrastructure;
using AElf.Types;
using Google.Protobuf.Reflection;
using Moq;
using Shouldly;
using Xunit;

namespace AElf.Kernel.SmartContract.Application;

// Reuse the real chain, registration cache, executive pool, context factory and execution services.
// Only IExecutive is probed: a real contract cannot safely demonstrate a forbidden Apply or a
// deliberately failing lazy descriptor enumerable.
public abstract class ContractExecutionTestBase : SmartContractTestBase
{
    protected static readonly Address BlockedAddress =
        Address.FromBase58("tHjyUJyDGoipsHXDV4WsV7KT8mwqZus4CxTb2Vb2G7VePef7g");

    protected async Task<ChainContext> PrepareAsync(Address address, Mock<IExecutive> executive)
    {
        var chain = await GetRequiredService<SmartContractHelper>().CreateChainWithGenesisContractAsync();
        var context = new ChainContext { BlockHash = chain.BestChainHash, BlockHeight = chain.BestChainHeight };
        var registration = GetRequiredService<IDefaultContractZeroCodeProvider>().DefaultContractZeroRegistration;
        await GetRequiredService<ISmartContractRegistrationProvider>()
            .SetSmartContractRegistrationAsync(context, address, registration);
        executive.SetupGet(e => e.ContractHash).Returns(registration.CodeHash);
        executive.SetupProperty(e => e.LastUsedTime);
        GetRequiredService<ISmartContractExecutiveProvider>().GetPool(address).Add(executive.Object);
        return context;
    }
}

public class ContractQueryHandlingTests : ContractExecutionTestBase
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
        var context = await PrepareAsync(BlockedAddress, executive);
        var service = GetRequiredService<ITransactionReadOnlyExecutionService>();

        var descriptors = await service.GetFileDescriptorsAsync(context, BlockedAddress);

        enumerated.ShouldBeFalse();
        GetRequiredService<ISmartContractExecutiveProvider>().GetPool(BlockedAddress).Single().ShouldBeSameAs(executive.Object);
        Should.Throw<InvalidOperationException>(() => descriptors.ToArray()).ShouldBeSameAs(failure);
        enumerated.ShouldBeTrue();
        executive.Verify(e => e.ApplyAsync(It.IsAny<ITransactionContext>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Descriptor_Query_Returns_Executive_Without_Applying_Method(bool files)
    {
        var executive = new Mock<IExecutive>(MockBehavior.Strict);
        executive.Setup(e => e.GetFileDescriptorSet()).Returns(new byte[] { 0 });
        executive.Setup(e => e.GetFileDescriptors()).Returns(new[] { Transaction.Descriptor.File });
        var context = await PrepareAsync(BlockedAddress, executive);
        var service = GetRequiredService<ITransactionReadOnlyExecutionService>();
        for (var i = 0; i < 2; i++)
        {
            if (files) (await service.GetFileDescriptorsAsync(context, BlockedAddress)).ShouldNotBeEmpty();
            else (await service.GetFileDescriptorSetAsync(context, BlockedAddress)).ShouldBe(new byte[] { 0 });
            GetRequiredService<ISmartContractExecutiveProvider>().GetPool(BlockedAddress).Single().ShouldBeSameAs(executive.Object);
        }
        executive.Verify(e => e.ApplyAsync(It.IsAny<ITransactionContext>()), Times.Never);
        if (files) executive.Verify(e => e.GetFileDescriptors(), Times.Exactly(2));
        else executive.Verify(e => e.GetFileDescriptorSet(), Times.Exactly(2));
    }
}
