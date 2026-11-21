using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AElf.Kernel.SmartContract.Infrastructure;
using AElf.Types;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Xunit;
using ContractServiceDescriptor = Google.Protobuf.Reflection.ServiceDescriptor;

namespace AElf.Kernel.SmartContract.Application;

public sealed class PlainTransactionExecutingServiceSyntheticExecutionTests : ContractExecutionTestBase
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

        var context = await PrepareAsync(target, executive);
        var service = GetRequiredService<IPlainTransactionExecutingService>();
        var logger = new Mock<ILogger<PlainTransactionExecutingService>>();
        ((PlainTransactionExecutingService)service).Logger = logger.Object;
        var blockHeader = CreateBlockHeader(context);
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
        var chain = await GetRequiredService<SmartContractHelper>().CreateChainWithGenesisContractAsync();
        var context = new ChainContext { BlockHash = chain.BestChainHash, BlockHeight = chain.BestChainHeight };
        var zero = GetRequiredService<IDefaultContractZeroCodeProvider>();
        var transaction = CreateTransaction(zero.ContractZeroAddress, "GetSmartContractRegistrationByAddress");
        transaction.Params = zero.ContractZeroAddress.ToByteString();
        var results = await GetRequiredService<IPlainTransactionExecutingService>().ExecuteAsync(new TransactionExecutingDto
        {
            BlockHeader = CreateBlockHeader(context), Transactions = new[] { transaction }
        }, CancellationToken.None);
        results.Single().Status.ShouldBe(TransactionResultStatus.Mined);
        SmartContractRegistration.Parser.ParseFrom(results.Single().ReturnValue).CodeHash.ShouldBe(zero.DefaultContractZeroRegistration.CodeHash);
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
        var context = await PrepareAsync(SampleAddress.AddressList[1], executive);
        var registration = GetRequiredService<IDefaultContractZeroCodeProvider>().DefaultContractZeroRegistration;
        await GetRequiredService<ISmartContractRegistrationProvider>().SetSmartContractRegistrationAsync(context, BypassedContractAddress, registration);
        GetRequiredService<ISmartContractExecutiveProvider>().GetPool(BypassedContractAddress).Add(executive.Object);
        var service = GetRequiredService<IPlainTransactionExecutingService>();
        var logger = new Mock<ILogger<PlainTransactionExecutingService>>();
        ((PlainTransactionExecutingService)service).Logger = logger.Object;
        var result = await service.ExecuteAsync(new TransactionExecutingDto
        {
            BlockHeader = CreateBlockHeader(context), Transactions = new[] { outer }
        }, CancellationToken.None);
        result.Single().Status.ShouldBe(TransactionResultStatus.Mined);
        executive.Verify(e => e.ApplyAsync(It.IsAny<ITransactionContext>()), Times.Once);
        GetRequiredService<ISmartContractExecutiveProvider>().GetPool(BypassedContractAddress).Single().ShouldBeSameAs(executive.Object);
        CountSyntheticExecutionLogs(logger, LogLevel.Information).ShouldBe(1);
        var skipped = logger.Invocations.Single(i => i.Method.Name == nameof(ILogger.Log) &&
            i.Arguments[2].ToString().Contains("was synthetically mined."));
        var fields = ((IEnumerable<KeyValuePair<string, object>>)skipped.Arguments[2]).ToDictionary(p => p.Key, p => p.Value);
        fields["TransactionId"].ShouldBe(CreateTransaction(BypassedContractAddress, "OtherMethod").GetHash().ToHex());
        fields["ContractAddress"].ShouldBe(BypassedContractAddress.ToBase58());
        logger.Invocations.ShouldNotContain(i => i.Method.Name == nameof(ILogger.BeginScope));
    }

    private static Mock<IExecutive> CreateExecutive()
    {
        var executive = new Mock<IExecutive>(MockBehavior.Strict);
        executive.SetupGet(e => e.Descriptors).Returns(new List<ContractServiceDescriptor>());
        return executive;
    }

    private static BlockHeader CreateBlockHeader(ChainContext context)
    {
        return new BlockHeader
        {
            PreviousBlockHash = context.BlockHash,
            Height = context.BlockHeight + 1,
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
            invocation.Arguments[2].ToString().Contains("was synthetically mined."));
    }
}
