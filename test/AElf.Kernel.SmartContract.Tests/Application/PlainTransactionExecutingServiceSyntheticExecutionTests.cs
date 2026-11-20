using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AElf.Kernel.FeatureDisable.Core;
using AElf.Kernel.SmartContract.Infrastructure;
using AElf.Types;
using Google.Protobuf;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Xunit;
using ContractServiceDescriptor = Google.Protobuf.Reflection.ServiceDescriptor;

namespace AElf.Kernel.SmartContract.Application;

public sealed class PlainTransactionExecutingServiceSyntheticExecutionTests
{
    private static readonly Address BypassedContractAddress =
        Address.FromBase58("tHjyUJyDGoipsHXDV4WsV7KT8mwqZus4CxTb2Vb2G7VePef7g");

    [Theory]
    [InlineData("Get", false)]
    [InlineData("OtherMethod", false)]
    [InlineData("MissingMethod", false)]
    [InlineData("OtherMethod", true)]
    public async Task ExecuteAsync_BypassedContract_Should_Mine_Without_Applying_Contract(string method, bool unknownFields)
    {
        var target = unknownFields
            ? Address.Parser.ParseFrom(Google.Protobuf.MessageExtensions.ToByteArray(BypassedContractAddress)
                .Concat(new byte[] { 0x10, 0x01 }).ToArray())
            : BypassedContractAddress;
        target.ToBase58().ShouldBe(BypassedContractAddress.ToBase58());
        var executive = CreateExecutive();
        executive.Setup(e => e.ApplyAsync(It.IsAny<ITransactionContext>()))
            .ThrowsAsync(new ShouldAssertException("Bypassed contract execution should not call ApplyAsync."));

        var service = CreateService(executive.Object);
        var logger = new Mock<ILogger<PlainTransactionExecutingService>>();
        service.Logger = logger.Object;
        var blockHeader = CreateBlockHeader();
        var returnSets = await service.ExecuteAsync(new TransactionExecutingDto
        {
            BlockHeader = blockHeader,
            Transactions = new[]
            {
                CreateTransaction(target, method)
            }
        }, CancellationToken.None);

        var returnSet = returnSets.Single();
        returnSet.Status.ShouldBe(TransactionResultStatus.Mined);
        returnSet.TransactionResult.Status.ShouldBe(TransactionResultStatus.Mined);
        returnSet.StateChanges.ShouldBeEmpty();
        returnSet.StateDeletes.ShouldBeEmpty();
        returnSet.Bloom.ShouldBe(ByteString.Empty);
        executive.Verify(e => e.ApplyAsync(It.IsAny<ITransactionContext>()), Times.Never);
        CountSyntheticExecutionLogs(logger, LogLevel.Information).ShouldBe(1);
        CountSyntheticExecutionLogs(logger, LogLevel.Warning).ShouldBe(0);
        logger.Invocations.ShouldNotContain(i => i.Method.Name == nameof(ILogger.BeginScope));
    }

    [Fact]
    public async Task ExecuteAsync_OtherContract_Should_Apply_Normally()
    {
        var executive = CreateExecutive();
        executive.Setup(e => e.ApplyAsync(It.IsAny<ITransactionContext>()))
            .Callback<ITransactionContext>(context => { context.Trace.ExecutionStatus = ExecutionStatus.Executed; })
            .Returns(Task.CompletedTask);

        var service = CreateService(executive.Object);
        var returnSets = await service.ExecuteAsync(new TransactionExecutingDto
        {
            BlockHeader = CreateBlockHeader(),
            Transactions = new[]
            {
                CreateTransaction(SampleAddress.AddressList[1])
            }
        }, CancellationToken.None);

        returnSets.Single().Status.ShouldBe(TransactionResultStatus.Mined);
        executive.Verify(e => e.ApplyAsync(It.IsAny<ITransactionContext>()), Times.Once);
    }

    [Fact]
    public async Task Inline_Transaction_To_Blocked_Address_Should_Not_Apply_Target()
    {
        var executive = CreateExecutive();
        var outer = CreateTransaction(SampleAddress.AddressList[1]);
        executive.Setup(e => e.ApplyAsync(It.IsAny<ITransactionContext>()))
            .Callback<ITransactionContext>(context =>
            {
                context.Transaction.To.ShouldBe(outer.To);
                context.Trace.ExecutionStatus = ExecutionStatus.Executed;
                context.Trace.InlineTransactions.Add(CreateTransaction(BypassedContractAddress, "OtherMethod"));
            }).Returns(Task.CompletedTask);
        var executiveService = new Mock<ISmartContractExecutiveService>();
        var service = CreateService(executive.Object, executiveService: executiveService);
        var logger = new Mock<ILogger<PlainTransactionExecutingService>>();
        service.Logger = logger.Object;
        var result = await service.ExecuteAsync(new TransactionExecutingDto
        {
            BlockHeader = CreateBlockHeader(), Transactions = new[] { outer }
        }, CancellationToken.None);
        result.Single().Status.ShouldBe(TransactionResultStatus.Mined);
        executive.Verify(e => e.ApplyAsync(It.IsAny<ITransactionContext>()), Times.Once);
        executiveService.Verify(s => s.GetExecutiveAsync(It.IsAny<IChainContext>(), BypassedContractAddress), Times.Once);
        CountSyntheticExecutionLogs(logger, LogLevel.Information).ShouldBe(1);
        var skipped = logger.Invocations.Single(i => i.Method.Name == nameof(ILogger.Log) &&
            i.Arguments[2].ToString().Contains("ContractExecutionSkipped"));
        var fields = ((IEnumerable<KeyValuePair<string, object>>)skipped.Arguments[2]).ToDictionary(p => p.Key, p => p.Value);
        fields["TransactionId"].ShouldBe(CreateTransaction(BypassedContractAddress, "OtherMethod").GetHash().ToHex());
        fields["ContractAddress"].ShouldBe(BypassedContractAddress.ToBase58());
        fields["Method"].ShouldBe("OtherMethod");
        logger.Invocations.ShouldNotContain(i => i.Method.Name == nameof(ILogger.BeginScope));
    }

    [Fact]
    public async Task Internal_Execution_Fault_Preserves_Full_Diagnostics_And_Original_Trace()
    {
        var inner = new IOException("state read failed");
        var failure = new InvalidOperationException("internal execution failure", inner);
        ITransactionContext observed = null;
        var executive = CreateExecutive();
        executive.Setup(e => e.ApplyAsync(It.IsAny<ITransactionContext>()))
            .Callback<ITransactionContext>(context => observed = context)
            .ThrowsAsync(failure);
        var executives = new Mock<ISmartContractExecutiveService>();
        var service = CreateService(executive.Object, executiveService: executives);
        var logger = new Mock<ILogger<PlainTransactionExecutingService>>();
        service.Logger = logger.Object;
        var thrown = await Should.ThrowAsync<InvalidOperationException>(() => service.ExecuteAsync(
            new TransactionExecutingDto
            {
                BlockHeader = CreateBlockHeader(),
                Transactions = new[] { CreateTransaction(SampleAddress.AddressList[1]) }
            }, CancellationToken.None));
        thrown.ShouldBeSameAs(failure);
        observed.Trace.ExecutionStatus.ShouldBe(ExecutionStatus.ContractError);
        // Rethrowing adds caller frames to the exception after the trace captured its original text.
        observed.Trace.Error.ShouldContain(failure.Message);
        observed.Trace.Error.ShouldContain(inner.Message);
        observed.Trace.Error.ShouldContain("ExecuteOneAsync");
        var errors = logger.Invocations.Where(i => i.Method.Name == nameof(ILogger.Log) &&
            (LogLevel)i.Arguments[0] == LogLevel.Error).ToList();
        errors.Count.ShouldBe(2); // Transaction and block failure boundaries both retain diagnostics.
        errors.ShouldAllBe(i => ReferenceEquals(i.Arguments[3], failure));
        failure.StackTrace.ShouldNotBeNullOrEmpty();
        failure.InnerException.ShouldBeSameAs(inner);
        executives.Verify(s => s.PutExecutiveAsync(It.IsAny<IChainContext>(), It.IsAny<Address>(), executive.Object), Times.Once);
    }

    [Fact]
    public async Task PreExecution_Plugin_And_Executive_Order_Should_Be_Preserved()
    {
        var executive = CreateExecutive();
        var outer = CreateTransaction(SampleAddress.AddressList[1]);
        var stages = new List<string>();
        executive.Setup(e => e.ApplyAsync(It.IsAny<ITransactionContext>()))
            .Callback<ITransactionContext>(context =>
            {
                context.Transaction.To.ShouldBe(outer.To);
                stages.Add("apply_outer");
                context.Trace.ExecutionStatus = ExecutionStatus.Executed;
            }).Returns(Task.CompletedTask);
        var plugin = new Mock<IPreExecutionPlugin>();
        plugin.Setup(p => p.GetPreTransactionsAsync(It.IsAny<IReadOnlyList<ContractServiceDescriptor>>(), It.IsAny<ITransactionContext>()))
            .Returns<IReadOnlyList<ContractServiceDescriptor>, ITransactionContext>((_, context) =>
            {
                stages.Add(context.Transaction.To == BypassedContractAddress ? "pre_blocked" : "pre_outer");
                return Task.FromResult<IEnumerable<Transaction>>(context.Transaction.To == outer.To
                    ? new[] { CreateTransaction(BypassedContractAddress, "OtherMethod") }
                    : Array.Empty<Transaction>());
            });
        var executiveService = new Mock<ISmartContractExecutiveService>();
        var service = CreateService(executive.Object, new[] { plugin.Object }, executiveService);
        executiveService.Setup(s => s.GetExecutiveAsync(It.IsAny<IChainContext>(), It.IsAny<Address>()))
            .Callback<IChainContext, Address>((_, address) => stages.Add(address == BypassedContractAddress ? "get_blocked" : "get_outer"))
            .ReturnsAsync(executive.Object);
        var result = await service.ExecuteAsync(new TransactionExecutingDto
        {
            BlockHeader = CreateBlockHeader(), Transactions = new[] { outer }
        }, CancellationToken.None);
        result.Single().Status.ShouldBe(TransactionResultStatus.Mined);
        stages.ShouldBe(new[] { "get_outer", "pre_outer", "get_blocked", "pre_blocked", "apply_outer" });
        executive.Verify(e => e.ApplyAsync(It.IsAny<ITransactionContext>()), Times.Once);
        executiveService.Verify(s => s.PutExecutiveAsync(It.IsAny<IChainContext>(), BypassedContractAddress, executive.Object), Times.Once);
    }

    private static PlainTransactionExecutingService CreateService(IExecutive executive, IEnumerable<IPreExecutionPlugin> prePlugins = null, Mock<ISmartContractExecutiveService> executiveService = null)
    {
        executiveService ??= new Mock<ISmartContractExecutiveService>();
        executiveService.Setup(s => s.GetExecutiveAsync(It.IsAny<IChainContext>(), It.IsAny<Address>()))
            .ReturnsAsync(executive);
        executiveService.Setup(s => s.PutExecutiveAsync(It.IsAny<IChainContext>(), It.IsAny<Address>(), executive))
            .Returns(Task.CompletedTask);

        var thresholdProvider = new Mock<IExecutionObserverThresholdProvider>();
        thresholdProvider.Setup(p => p.GetExecutionObserverThreshold(It.IsAny<IBlockIndex>()))
            .Returns(new ExecutionObserverThreshold
            {
                ExecutionBranchThreshold = SmartContractConstants.ExecutionBranchThreshold,
                ExecutionCallThreshold = SmartContractConstants.ExecutionCallThreshold
            });

        var featureDisableService = new Mock<IFeatureDisableService>();
        featureDisableService.Setup(s => s.IsFeatureDisabledAsync(It.IsAny<string[]>()))
            .ReturnsAsync(false);

        return new PlainTransactionExecutingService(
            executiveService.Object,
            new List<IPostExecutionPlugin>(),
            prePlugins ?? new List<IPreExecutionPlugin>(),
            new TransactionContextFactory(thresholdProvider.Object),
            featureDisableService.Object,
            ResolveSyntheticTransactionExecutionProvider());
    }

    private static ISyntheticTransactionExecutionProvider ResolveSyntheticTransactionExecutionProvider()
    {
        return new ServiceCollection()
            .AddSingleton<ISyntheticTransactionExecutionProvider, SyntheticTransactionExecutionProvider>()
            .BuildServiceProvider()
            .GetRequiredService<ISyntheticTransactionExecutionProvider>();
    }

    private static Mock<IExecutive> CreateExecutive()
    {
        var executive = new Mock<IExecutive>();
        executive.SetupGet(e => e.Descriptors).Returns(new List<ContractServiceDescriptor>());
        return executive;
    }

    private static BlockHeader CreateBlockHeader()
    {
        return new BlockHeader
        {
            PreviousBlockHash = Hash.Empty,
            Height = 2,
            ChainId = 123,
            SignerPubkey = ByteString.CopyFrom(new byte[] { 1 }),
            MerkleTreeRootOfTransactions = Hash.Empty,
            MerkleTreeRootOfWorldState = Hash.Empty,
            MerkleTreeRootOfTransactionStatus = Hash.Empty,
            Time = TimestampHelper.GetUtcNow()
        };
    }

    private static Transaction CreateTransaction(Address to, string method = "Get")
    {
        return new Transaction
        {
            From = SampleAddress.AddressList[0],
            To = to,
            MethodName = method,
            Params = ByteString.Empty
        };
    }

    private static int CountSyntheticExecutionLogs(Mock<ILogger<PlainTransactionExecutingService>> logger,
        LogLevel logLevel)
    {
        return logger.Invocations.Count(invocation =>
            invocation.Method.Name == nameof(ILogger.Log) &&
            (LogLevel)invocation.Arguments[0] == logLevel &&
            invocation.Arguments[2].ToString().Contains("ContractExecutionSkipped"));
    }
}
