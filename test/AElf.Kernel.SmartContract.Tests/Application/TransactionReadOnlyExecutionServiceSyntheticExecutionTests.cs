using System.Linq;
using System.Threading.Tasks;
using AElf.Kernel.SmartContract.Infrastructure;
using AElf.Types;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Xunit;

namespace AElf.Kernel.SmartContract.Application;

public sealed class TransactionReadOnlyExecutionServiceSyntheticExecutionTests : SmartContractTestBase
{
    private static readonly Address BlockedAddress =
        Address.FromBase58("tHjyUJyDGoipsHXDV4WsV7KT8mwqZus4CxTb2Vb2G7VePef7g");

    [Theory]
    [InlineData("Get", false)]
    [InlineData("OtherMethod", false)]
    [InlineData("MissingMethod", false)]
    [InlineData("OtherMethod", true)]
    public async Task ExecuteAsync_BypassedContract_Should_Not_Acquire_Executive(string method, bool unknownFields)
    {
        var chain = await GetRequiredService<SmartContractHelper>().CreateChainWithGenesisContractAsync();
        var target = unknownFields ? Address.Parser.ParseFrom(Google.Protobuf.MessageExtensions.ToByteArray(BlockedAddress)
            .Concat(new byte[] { 0x10, 0x01 }).ToArray()) : BlockedAddress;
        target.Value.ShouldBe(BlockedAddress.Value);
        if (unknownFields) target.Equals(BlockedAddress).ShouldBeFalse();
        var service = GetRequiredService<ITransactionReadOnlyExecutionService>();
        var logger = new Mock<ILogger<TransactionReadOnlyExecutionService>>();
        ((TransactionReadOnlyExecutionService)service).Logger = logger.Object;
        var trace = await service.ExecuteAsync(new ChainContext { BlockHash = chain.BestChainHash, BlockHeight = chain.BestChainHeight },
            new Transaction { From = SampleAddress.AddressList[0], To = target, MethodName = method }, TimestampHelper.GetUtcNow());
        trace.ExecutionStatus.ShouldBe(ExecutionStatus.Executed);
        trace.ReturnValue.ShouldBe(ByteString.Empty);
        trace.Error.ShouldBeEmpty();
        GetRequiredService<ISmartContractExecutiveProvider>().GetExecutivePools().ContainsKey(target).ShouldBeFalse();
        logger.Invocations.Count(i => i.Method.Name == nameof(ILogger.Log) && (LogLevel)i.Arguments[0] == LogLevel.Information &&
            i.Arguments[2].ToString().Contains("was synthetically executed.")).ShouldBe(1);
    }

    [Fact]
    public async Task Normal_Address_Executes_Existing_Genesis_Contract()
    {
        var chain = await GetRequiredService<SmartContractHelper>().CreateChainWithGenesisContractAsync();
        var zero = GetRequiredService<IDefaultContractZeroCodeProvider>();
        var trace = await GetRequiredService<ITransactionReadOnlyExecutionService>().ExecuteAsync(
            new ChainContext { BlockHash = chain.BestChainHash, BlockHeight = chain.BestChainHeight },
            new Transaction { From = zero.ContractZeroAddress, To = zero.ContractZeroAddress,
                MethodName = "GetSmartContractRegistrationByAddress", Params = zero.ContractZeroAddress.ToByteString() }, TimestampHelper.GetUtcNow());
        trace.ExecutionStatus.ShouldBe(ExecutionStatus.Executed);
        SmartContractRegistration.Parser.ParseFrom(trace.ReturnValue).CodeHash.ShouldBe(zero.DefaultContractZeroRegistration.CodeHash);
        GetRequiredService<ISmartContractExecutiveProvider>().GetPool(zero.ContractZeroAddress).Count.ShouldBeGreaterThan(0);
    }
}
