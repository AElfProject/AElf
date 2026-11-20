using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AElf.Contracts.MultiToken;
using AElf.Kernel;
using AElf.Kernel.Blockchain.Application;
using AElf.Kernel.Blockchain.Domain;
using AElf.Kernel.SmartContract;
using AElf.Kernel.SmartContract.Application;
using AElf.Kernel.SmartContract.Infrastructure;
using AElf.Kernel.TransactionPool;
using AElf.Kernel.TransactionPool.Infrastructure;
using AElf.Types;
using AElf.WebApp.Application.Chain.Dto;
using AElf.WebApp.Application.Chain.Infrastructure;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Volo.Abp.ObjectMapping;
using Xunit;
using Xunit.Abstractions;

namespace AElf.WebApp.Application.Chain.Tests;

// Direct-construction probes set AppService static dependencies shared with the HTTP tests.
[CollectionDefinition(nameof(ContractQueryAppServiceSafetyCollection), DisableParallelization = true)]
public class ContractQueryAppServiceSafetyCollection { }

[Collection(nameof(ContractQueryAppServiceSafetyCollection))]
public class ContractQueryAppServiceSafetyTests : WebAppTestBase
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
        const string sensitive = "private-input-not-for-logs";
        var address = endpoint == "normal" ? SampleAddress.AddressList[1] :
            Address.FromBase58("tHjyUJyDGoipsHXDV4WsV7KT8mwqZus4CxTb2Vb2G7VePef7g");
        var tx = new Transaction
        {
            From = SampleAddress.AddressList[0], To = address, MethodName = "Transfer",
            Params = invalidParams ? ByteString.CopyFrom(new byte[] { 0xff }) : new TransferInput
            {
                To = SampleAddress.AddressList[1], Symbol = "TEST", Amount = 1, Memo = sensitive
            }.ToByteString()
        };
        var id = tx.GetHash();
        var blockchain = new Mock<IBlockchainService>();
        blockchain.Setup(s => s.GetChainId()).Returns(123);
        blockchain.Setup(s => s.GetChainAsync()).ReturnsAsync(new AElf.Kernel.Chain
            { Id = 123, BestChainHash = Hash.Empty, BestChainHeight = 1 });
        var block = new Block
        {
            Header = new BlockHeader
            {
                Height = 1, ChainId = 123, PreviousBlockHash = Hash.Empty,
                MerkleTreeRootOfTransactions = Hash.Empty, MerkleTreeRootOfWorldState = Hash.Empty,
                MerkleTreeRootOfTransactionStatus = Hash.Empty, Time = TimestampHelper.GetUtcNow()
            }, Body = new BlockBody()
        };
        block.Body.TransactionIds.Add(id);
        blockchain.Setup(s => s.GetBlockByHashAsync(It.IsAny<Hash>())).ReturnsAsync(block);
        var manager = new Mock<ITransactionManager>();
        manager.Setup(m => m.GetTransactionAsync(id)).ReturnsAsync(tx);
        var proxy = new Mock<ITransactionResultProxyService> { DefaultValue = DefaultValue.Mock };
        proxy.Setup(p => p.TransactionPoolService.GetQueuedTransactionAsync(id)).ReturnsAsync((QueuedTransaction)null);
        var result = new TransactionResult { TransactionId = id, Status = TransactionResultStatus.Mined, BlockNumber = 1 };
        proxy.Setup(p => p.TransactionResultQueryService.GetTransactionResultAsync(id)).ReturnsAsync(result);
        proxy.Setup(p => p.TransactionResultQueryService.GetTransactionResultAsync(id, It.IsAny<Hash>())).ReturnsAsync(result);
        var executive = new Mock<IExecutive>(MockBehavior.Strict);
        executive.Setup(e => e.GetFileDescriptors()).Returns(new[] { TransferInput.Descriptor.File });
        var executives = new Mock<ISmartContractExecutiveService>();
        executives.Setup(s => s.GetExecutiveAsync(It.IsAny<IChainContext>(), address)).ReturnsAsync(executive.Object);
        executives.Setup(s => s.PutExecutiveAsync(It.IsAny<IChainContext>(), address, executive.Object)).Returns(Task.CompletedTask);
        var readOnly = new TransactionReadOnlyExecutionService(executives.Object, Mock.Of<ITransactionContextFactory>(),
            new SyntheticTransactionExecutionProvider());
        var kernelLog = new Mock<ILogger<TransactionReadOnlyExecutionService>>();
        readOnly.Logger = kernelLog.Object;
        var options = new Mock<IOptionsMonitor<WebAppOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new WebAppOptions());
        var txOptions = new Mock<IOptionsMonitor<TransactionOptions>>();
        txOptions.SetupGet(o => o.CurrentValue).Returns(new TransactionOptions());
        var service = new TransactionResultAppService(proxy.Object, manager.Object, blockchain.Object, readOnly,
            GetRequiredService<IObjectMapper<ChainApplicationWebAppAElfModule>>(),
            Mock.Of<ITransactionResultStatusCacheProvider>(), options.Object, txOptions.Object);
        var appLog = new Mock<ILogger<TransactionResultAppService>>();
        service.Logger = appLog.Object;
        TransactionResultDto output;
        if (endpoint == "transactionResultWithBVP") output = await service.GetTransactionResultWithBVPAsync(id.ToHex());
        else if (endpoint == "transactionResults") output = (await service.GetTransactionResultsAsync(Hash.Empty.ToHex())).Single();
        else output = await service.GetTransactionResultAsync(id.ToHex());
        output.Transaction.Params.ShouldBe(invalidParams ? tx.Params.ToBase64() : TransferInput.Parser.ParseFrom(tx.Params).ToString());
        executives.Verify(s => s.GetExecutiveAsync(It.IsAny<IChainContext>(), address), Times.Once);
        executive.Verify(e => e.ApplyAsync(It.IsAny<ITransactionContext>()), Times.Never);
        var logs = appLog.Invocations.Where(i => i.Method.Name == nameof(ILogger.Log)).ToList();
        logs.ShouldContain(i => (LogLevel)i.Arguments[0] == (invalidParams ? LogLevel.Error : LogLevel.Information));
        logs.ShouldAllBe(i => !i.Arguments[2].ToString().Contains(sensitive));
        if (invalidParams)
            logs.Single().Arguments[3].ShouldBeOfType<InvalidProtocolBufferException>();
        kernelLog.Invocations.ShouldContain(i => i.Method.Name == nameof(ILogger.Log) &&
            (LogLevel)i.Arguments[0] == LogLevel.Information &&
            i.Arguments[2].ToString().Contains("through executive"));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task File_Descriptor_App_Query_Uses_Executive_Without_Applying_Method(bool blocked)
    {
        var address = blocked ? Address.FromBase58("tHjyUJyDGoipsHXDV4WsV7KT8mwqZus4CxTb2Vb2G7VePef7g") :
            SampleAddress.AddressList[1];
        var blockchain = new Mock<IBlockchainService>();
        blockchain.Setup(s => s.GetChainId()).Returns(123);
        blockchain.Setup(s => s.GetChainAsync()).ReturnsAsync(new AElf.Kernel.Chain
            { Id = 123, BestChainHash = Hash.Empty, BestChainHeight = 1 });
        var executive = new Mock<IExecutive>(MockBehavior.Strict);
        executive.Setup(e => e.GetFileDescriptorSet()).Returns(new byte[] { 0 });
        var executives = new Mock<ISmartContractExecutiveService>();
        executives.Setup(s => s.GetExecutiveAsync(It.IsAny<IChainContext>(), address)).ReturnsAsync(executive.Object);
        executives.Setup(s => s.PutExecutiveAsync(It.IsAny<IChainContext>(), address, executive.Object)).Returns(Task.CompletedTask);
        var readOnly = new TransactionReadOnlyExecutionService(executives.Object, Mock.Of<ITransactionContextFactory>(),
            new SyntheticTransactionExecutionProvider());
        var service = new ContractFileDescriptorSetAppService(blockchain.Object, readOnly);
        var logger = new Mock<ILogger<TransactionReadOnlyExecutionService>>();
        readOnly.Logger = logger.Object;
        (await service.GetContractFileDescriptorSetAsync(address.ToBase58())).ShouldBe(new byte[] { 0 });
        executive.Verify(e => e.ApplyAsync(It.IsAny<ITransactionContext>()), Times.Never);
        executives.Verify(s => s.GetExecutiveAsync(It.IsAny<IChainContext>(), address), Times.Once);
        logger.Invocations.ShouldContain(i => i.Method.Name == nameof(ILogger.Log) &&
            (LogLevel)i.Arguments[0] == LogLevel.Information &&
            i.Arguments[2].ToString().Contains("through executive"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Descriptor_Query_Preserves_Original_Warning_And_Error_Mapping(bool invalidAddress)
    {
        var failure = new InvalidOperationException("descriptor service failure", new Exception("inner diagnostic"));
        var blockchain = new Mock<IBlockchainService>();
        blockchain.Setup(s => s.GetChainAsync()).ReturnsAsync(new AElf.Kernel.Chain
            { Id = 123, BestChainHash = Hash.Empty, BestChainHeight = 1 });
        var readOnly = new Mock<ITransactionReadOnlyExecutionService>();
        readOnly.Setup(s => s.GetFileDescriptorSetAsync(It.IsAny<IChainContext>(), It.IsAny<Address>())).ThrowsAsync(failure);
        var service = new ContractFileDescriptorSetAppService(blockchain.Object, readOnly.Object);
        var logger = new Mock<ILogger<ContractFileDescriptorSetAppService>>();
        service.Logger = logger.Object;
        var error = await Should.ThrowAsync<Volo.Abp.UserFriendlyException>(() => service.GetContractFileDescriptorSetAsync(
            invalidAddress ? "invalid-private-address" : SampleAddress.AddressList[1].ToBase58()));
        error.Code.ShouldBe(Error.NotFound.ToString());
        var log = logger.Invocations.Single(i => i.Method.Name == nameof(ILogger.Log));
        ((LogLevel)log.Arguments[0]).ShouldBe(LogLevel.Warning);
        log.Arguments[3].ShouldNotBeNull();
        if (invalidAddress)
            readOnly.Invocations.ShouldBeEmpty();
        else
            log.Arguments[3].ShouldBeSameAs(failure);
    }

}
