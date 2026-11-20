using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AElf.Kernel.SmartContract.Infrastructure;
using AElf.Types;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Xunit;
using ContractServiceDescriptor = Google.Protobuf.Reflection.ServiceDescriptor;

namespace AElf.Kernel.SmartContract.Application;

public sealed class TransactionReadOnlyExecutionServiceSyntheticExecutionTests
{
    private static readonly Address BypassedContractAddress =
        Address.FromBase58("tHjyUJyDGoipsHXDV4WsV7KT8mwqZus4CxTb2Vb2G7VePef7g");

    [Theory]
    [InlineData("Get", false)]
    [InlineData("OtherMethod", false)]
    [InlineData("MissingMethod", false)]
    [InlineData("OtherMethod", true)]
    public async Task ExecuteAsync_BypassedContract_Should_Not_Apply_Contract(string method, bool unknownFields)
    {
        var target = unknownFields
            ? Address.Parser.ParseFrom(Google.Protobuf.MessageExtensions.ToByteArray(BypassedContractAddress)
                .Concat(new byte[] { 0x10, 0x01 }).ToArray())
            : BypassedContractAddress;
        target.ToBase58().ShouldBe(BypassedContractAddress.ToBase58());
        var executive = new Mock<IExecutive>();
        executive.SetupGet(e => e.Descriptors).Returns(new List<ContractServiceDescriptor>());
        executive.Setup(e => e.ApplyAsync(It.IsAny<ITransactionContext>()))
            .ThrowsAsync(new ShouldAssertException("Bypassed read-only execution should not call ApplyAsync."));

        var executiveService = new Mock<ISmartContractExecutiveService>();
        executiveService.Setup(s => s.GetExecutiveAsync(It.IsAny<IChainContext>(), It.IsAny<Address>()))
            .ReturnsAsync(executive.Object);
        executiveService.Setup(s =>
                s.PutExecutiveAsync(It.IsAny<IChainContext>(), It.IsAny<Address>(), executive.Object))
            .Returns(Task.CompletedTask);

        var thresholdProvider = new Mock<IExecutionObserverThresholdProvider>();
        thresholdProvider.Setup(p => p.GetExecutionObserverThreshold(It.IsAny<IBlockIndex>()))
            .Returns(new ExecutionObserverThreshold
            {
                ExecutionBranchThreshold = SmartContractConstants.ExecutionBranchThreshold,
                ExecutionCallThreshold = SmartContractConstants.ExecutionCallThreshold
            });

        var service = new TransactionReadOnlyExecutionService(
            executiveService.Object,
            new TransactionContextFactory(thresholdProvider.Object),
            ResolveSyntheticTransactionExecutionProvider());
        var logger = new Mock<ILogger<TransactionReadOnlyExecutionService>>();
        service.Logger = logger.Object;

        var trace = await service.ExecuteAsync(new ChainContext
        {
            BlockHash = Hash.Empty,
            BlockHeight = 1
        }, new Transaction
        {
            From = SampleAddress.AddressList[0],
            To = target,
            MethodName = method,
            Params = ByteString.Empty
        }, TimestampHelper.GetUtcNow());

        trace.ExecutionStatus.ShouldBe(ExecutionStatus.Executed);
        executive.Verify(e => e.ApplyAsync(It.IsAny<ITransactionContext>()), Times.Never);
        executiveService.Verify(s => s.GetExecutiveAsync(It.IsAny<IChainContext>(), It.IsAny<Address>()), Times.Never);
        CountSyntheticExecutionLogs(logger).ShouldBe(1);
    }

    [Fact]
    public async Task ExecuteAsync_Normal_Address_Should_Apply_Contract()
    {
        var executive = new Mock<IExecutive>();
        executive.Setup(e => e.ApplyAsync(It.IsAny<ITransactionContext>()))
            .Callback<ITransactionContext>(context => context.Trace.ExecutionStatus = ExecutionStatus.Executed)
            .Returns(Task.CompletedTask);
        var executiveService = new Mock<ISmartContractExecutiveService>();
        executiveService.Setup(s => s.GetExecutiveAsync(It.IsAny<IChainContext>(), It.IsAny<Address>()))
            .ReturnsAsync(executive.Object);
        executiveService.Setup(s => s.PutExecutiveAsync(It.IsAny<IChainContext>(), It.IsAny<Address>(), executive.Object))
            .Returns(Task.CompletedTask);
        var threshold = new Mock<IExecutionObserverThresholdProvider>();
        threshold.Setup(s => s.GetExecutionObserverThreshold(It.IsAny<IBlockIndex>()))
            .Returns(new ExecutionObserverThreshold());
        var service = new TransactionReadOnlyExecutionService(executiveService.Object,
            new TransactionContextFactory(threshold.Object), ResolveSyntheticTransactionExecutionProvider());
        var trace = await service.ExecuteAsync(new ChainContext { BlockHash = Hash.Empty, BlockHeight = 1 },
            new Transaction { From = SampleAddress.AddressList[0], To = SampleAddress.AddressList[1], MethodName = "View" },
            TimestampHelper.GetUtcNow());
        trace.ExecutionStatus.ShouldBe(ExecutionStatus.Executed);
        executive.Verify(e => e.ApplyAsync(It.IsAny<ITransactionContext>()), Times.Once);
        executiveService.Verify(s => s.PutExecutiveAsync(It.IsAny<IChainContext>(), It.IsAny<Address>(), executive.Object), Times.Once);
    }

    private static ISyntheticTransactionExecutionProvider ResolveSyntheticTransactionExecutionProvider()
    {
        return new ServiceCollection()
            .AddSingleton<ISyntheticTransactionExecutionProvider, SyntheticTransactionExecutionProvider>()
            .BuildServiceProvider()
            .GetRequiredService<ISyntheticTransactionExecutionProvider>();
    }

    private static int CountSyntheticExecutionLogs(Mock<ILogger<TransactionReadOnlyExecutionService>> logger)
    {
        return logger.Invocations.Count(invocation =>
            invocation.Method.Name == nameof(ILogger.Log) &&
            (LogLevel)invocation.Arguments[0] == LogLevel.Information &&
            invocation.Arguments[2].ToString().Contains("was synthetically executed."));
    }
}
