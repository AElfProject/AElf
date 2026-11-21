using System;
using System.Linq;
using System.Threading.Tasks;
using AElf.Kernel;
using AElf.Kernel.Blockchain.Application;
using AElf.Kernel.SmartContract;
using AElf.Kernel.SmartContract.Application;
using AElf.Kernel.SmartContract.Infrastructure;
using AElf.Kernel.TransactionPool.Application;
using AElf.Types;
using AElf.WebApp.Application.Chain.Dto;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Volo.Abp;
using Xunit;
using Xunit.Abstractions;

namespace AElf.WebApp.Application.Chain.Tests;

// The descriptor AppService has static dependencies; use the repository's serial collection.
[CollectionDefinition(nameof(ContractQueryAppServiceSafetyCollection), DisableParallelization = true)]
public class ContractQueryAppServiceSafetyCollection { }

[Collection(nameof(ContractQueryAppServiceSafetyCollection))]
public class ContractQueryAppServiceSafetyTests : RpcSafetyTestBase
{
    public ContractQueryAppServiceSafetyTests(ITestOutputHelper output) : base(output) { }

    [Theory]
    [InlineData("transactionResult", false)]
    [InlineData("transactionResultWithBVP", false)]
    [InlineData("transactionResults", false)]
    [InlineData("transactionResult", true)]
    [InlineData("normal", false)]
    public async Task Result_Query_Formats_Stored_Parameters_Without_Replaying_Contract(string endpoint, bool invalidParams)
    {
        var target = endpoint == "normal" ? Zero : BlockedAddress;
        var probe = endpoint == "normal" ? null : await PrepareTargetAsync(target);
        var tx = await SignedAsync(target, "GetContractInfo", invalidParams ? ByteString.CopyFrom(new byte[] { 0xff }) : Zero.ToByteString());
        await GetRequiredService<ITransactionPoolService>().AddTransactionsAsync(new[] { tx });
        var service = GetRequiredService<TransactionResultAppService>();
        var log = invalidParams ? new Mock<ILogger<TransactionResultAppService>>() : null;
        if (log != null) service.Logger = log.Object;
        TransactionResultDto output;
        if (endpoint == "transactionResults")
        {
            var chain = await Helper.GetChainContextAsync();
            var block = Helper.GenerateBlock(chain.BlockHash, chain.BlockHeight, new[] { tx });
            await GetRequiredService<IBlockchainService>().AddBlockAsync(block);
            output = (await service.GetTransactionResultsAsync(block.GetHash().ToHex())).Single();
        }
        else if (endpoint == "transactionResultWithBVP") output = await service.GetTransactionResultWithBVPAsync(tx.GetHash().ToHex());
        else output = await service.GetTransactionResultAsync(tx.GetHash().ToHex());
        output.Transaction.Params.ShouldBe(invalidParams ? tx.Params.ToBase64() : JsonFormatter.ToDiagnosticString(Zero));
        if (probe != null)
        {
            probe.Verify(e => e.ApplyAsync(It.IsAny<ITransactionContext>()), Times.Never);
            probe.Verify(e => e.GetFileDescriptors(), Times.Once);
            GetRequiredService<ISmartContractExecutiveProvider>().GetPool(target).Single().ShouldBeSameAs(probe.Object);
        }
        if (invalidParams)
        {
            var entry = log.Invocations.Single(i => i.Method.Name == nameof(ILogger.Log));
            ((LogLevel)entry.Arguments[0]).ShouldBe(LogLevel.Error);
            entry.Arguments[3].ShouldBeOfType<InvalidProtocolBufferException>();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Descriptor_Query_Uses_Existing_Executive_Without_Applying_Method(bool blocked)
    {
        var target = blocked ? BlockedAddress : Zero;
        var probe = blocked ? await PrepareTargetAsync(target) : null;
        var output = await GetRequiredService<IContractFileDescriptorSetAppService>().GetContractFileDescriptorSetAsync(target.ToBase58());
        FileDescriptorSet.Parser.ParseFrom(output).File.Count.ShouldBeGreaterThan(0);
        probe?.Verify(e => e.ApplyAsync(It.IsAny<ITransactionContext>()), Times.Never);
        if (probe != null) GetRequiredService<ISmartContractExecutiveProvider>().GetPool(target).Single().ShouldBeSameAs(probe.Object);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Descriptor_Query_Preserves_Original_Error_And_Warning(bool invalidAddress)
    {
        var service = GetRequiredService<ContractFileDescriptorSetAppService>();
        var logger = new Mock<ILogger<ContractFileDescriptorSetAppService>>();
        service.Logger = logger.Object;
        var error = await Should.ThrowAsync<UserFriendlyException>(() => service.GetContractFileDescriptorSetAsync(
            invalidAddress ? "invalid-address" : SampleAddress.AddressList[0].ToBase58()));
        error.Code.ShouldBe(Error.NotFound.ToString());
        var log = logger.Invocations.Single(i => i.Method.Name == nameof(ILogger.Log));
        ((LogLevel)log.Arguments[0]).ShouldBe(LogLevel.Warning);
        log.Arguments[3].ShouldNotBeNull();
    }
}
