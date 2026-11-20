using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AElf.Cryptography;
using AElf.Cryptography.ECDSA;
using AElf.Kernel;
using AElf.Kernel.Blockchain.Application;
using AElf.Kernel.SmartContract;
using AElf.Kernel.SmartContract.Application;
using AElf.Kernel.SmartContract.Infrastructure;
using AElf.Kernel.TransactionPool;
using AElf.Types;
using AElf.WebApp.Application.Chain.Dto;
using AElf.WebApp.Application.Chain.Infrastructure;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Volo.Abp;
using Volo.Abp.EventBus.Local;
using Volo.Abp.ObjectMapping;
using Xunit;

namespace AElf.WebApp.Application.Chain.Tests;

// Controlled transactions and strict execution probes; no deployed malicious code is loaded.
public class TransactionAppServiceBlockedContractTests
{
    private static readonly Address BlockedAddress =
        Address.FromBase58("tHjyUJyDGoipsHXDV4WsV7KT8mwqZus4CxTb2Vb2G7VePef7g");
    private readonly Mock<IBlockchainService> _blockchain = new();
    private readonly MultiTransactionOptions _gatewayOptions = new();
    private readonly Mock<ITransactionReadOnlyExecutionService> _readOnly = new();
    private readonly Mock<IPlainTransactionExecutingService> _executor = new();
    private readonly Mock<ITransactionResultStatusCacheProvider> _cache = new();
    private readonly Mock<ILocalEventBus> _events = new();
    private readonly Mock<ILogger<TransactionAppService>> _logger = new();
    private readonly TransactionAppService _service;

    public TransactionAppServiceBlockedContractTests()
    {
        _blockchain.Setup(s => s.GetChainId()).Returns(123);
        _blockchain.Setup(s => s.GetChainAsync()).ReturnsAsync(new AElf.Kernel.Chain
        {
            Id = 123, BestChainHash = Hash.Empty, BestChainHeight = 1
        });
        _readOnly.Setup(s => s.ExecuteAsync(It.IsAny<IChainContext>(), It.IsAny<Transaction>(), It.IsAny<Timestamp>()))
            .ReturnsAsync(new TransactionTrace { ExecutionStatus = ExecutionStatus.Executed });
        _readOnly.Setup(s => s.GetFileDescriptorsAsync(It.IsAny<IChainContext>(), It.IsAny<Address>()))
            .ReturnsAsync(Array.Empty<FileDescriptor>());
        _executor.Setup(s => s.ExecuteAsync(It.IsAny<TransactionExecutingDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ExecutionReturnSet>
            {
                new() { Status = TransactionResultStatus.Mined, TransactionResult = new TransactionResult() }
            });
        _service = CreateService(_readOnly.Object);
    }

    private TransactionAppService CreateService(ITransactionReadOnlyExecutionService readOnly)
    {
        var options = new Mock<IOptionsMonitor<WebAppOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new WebAppOptions());
        var multiOptions = new Mock<IOptionsSnapshot<MultiTransactionOptions>>();
        multiOptions.SetupGet(o => o.Value).Returns(_gatewayOptions);
        return new TransactionAppService(readOnly, _blockchain.Object,
            Mock.Of<IObjectMapper<ChainApplicationWebAppAElfModule>>(), _cache.Object, _executor.Object,
            options.Object, multiOptions.Object) { Logger = _logger.Object, LocalEventBus = _events.Object };
    }

    private static TransactionReadOnlyExecutionService ActualReadOnly(Mock<ISmartContractExecutiveService> executives)
    {
        var thresholds = new Mock<IExecutionObserverThresholdProvider>();
        thresholds.Setup(s => s.GetExecutionObserverThreshold(It.IsAny<IBlockIndex>()))
            .Returns(new ExecutionObserverThreshold());
        return new TransactionReadOnlyExecutionService(executives.Object,
            new TransactionContextFactory(thresholds.Object), new SyntheticTransactionExecutionProvider());
    }

    [Theory]
    [InlineData("Get", false)]
    [InlineData("OtherMethod", false)]
    [InlineData("MissingMethod", false)]
    [InlineData("Get", true)]
    [InlineData("OtherMethod", true)]
    [InlineData("MissingMethod", true)]
    public async Task Execute_Transaction_Preserves_Synthetic_Response_Without_Acquiring_Executive(string method, bool unknownFields)
    {
        var target = unknownFields
            ? Address.Parser.ParseFrom(Google.Protobuf.MessageExtensions.ToByteArray(BlockedAddress)
                .Concat(new byte[] { 0x10, 0x01 }).ToArray())
            : BlockedAddress;
        target.Value.ShouldBe(BlockedAddress.Value);
        if (unknownFields) target.Equals(BlockedAddress).ShouldBeFalse();
        var executives = new Mock<ISmartContractExecutiveService>(MockBehavior.Strict);
        var service = CreateService(ActualReadOnly(executives));
        var transaction = CreateSignedTransaction(target, method);

        (await service.ExecuteTransactionAsync(new ExecuteTransactionDto
            { RawTransaction = transaction.ToByteArray().ToHex() })).ShouldBe(string.Empty);

        executives.Invocations.ShouldBeEmpty(); // Neither executive acquisition, descriptor query nor ApplyAsync.
        _executor.Invocations.ShouldBeEmpty();
        _cache.Invocations.ShouldBeEmpty();
        _events.Invocations.ShouldBeEmpty();
        RejectionLogs().ShouldBeEmpty();
    }

    [Fact]
    public async Task Execute_Transaction_Normal_Address_Preserves_ReadOnly_Return_Value()
    {
        var executive = new Mock<IExecutive>(MockBehavior.Strict);
        executive.Setup(e => e.ApplyAsync(It.IsAny<ITransactionContext>()))
            .Callback<ITransactionContext>(context =>
            {
                context.Trace.ExecutionStatus = ExecutionStatus.Executed;
                context.Trace.ReturnValue = ByteString.CopyFromUtf8("normal response");
            }).Returns(Task.CompletedTask);
        var executives = new Mock<ISmartContractExecutiveService>();
        executives.Setup(s => s.GetExecutiveAsync(It.IsAny<IChainContext>(), It.IsAny<Address>())).ReturnsAsync(executive.Object);
        executives.Setup(s => s.PutExecutiveAsync(It.IsAny<IChainContext>(), It.IsAny<Address>(), executive.Object)).Returns(Task.CompletedTask);
        var service = CreateService(ActualReadOnly(executives));
        var transaction = CreateSignedTransaction(SampleAddress.AddressList[1], "View");

        (await service.ExecuteTransactionAsync(new ExecuteTransactionDto
            { RawTransaction = transaction.ToByteArray().ToHex() })).ShouldBe(ByteString.CopyFromUtf8("normal response").ToByteArray().ToHex());

        executive.Verify(e => e.ApplyAsync(It.IsAny<ITransactionContext>()), Times.Once);
        executives.Verify(s => s.PutExecutiveAsync(It.IsAny<IChainContext>(), transaction.To, executive.Object), Times.Once);
    }

    [Theory]
    [InlineData("executeRawTransaction", "Get")]
    [InlineData("executeRawTransaction", "OtherMethod")]
    [InlineData("executeRawTransaction", "MissingMethod")]
    [InlineData("calculateTransactionFee", "Get")]
    [InlineData("calculateTransactionFee", "OtherMethod")]
    [InlineData("calculateTransactionFee", "MissingMethod")]
    public async Task Raw_And_Fee_Reject_All_Methods_Before_Their_Additional_Paths(string endpoint, string method)
    {
        for (var caller = 0; caller < 2; caller++)
        {
            var transaction = CreateSignedTransaction(BlockedAddress, method);
            var exception = await Should.ThrowAsync<UserFriendlyException>(() => Invoke(endpoint, transaction));
            exception.Code.ShouldBe(Error.InvalidTransaction.ToString());
        }
        _readOnly.Invocations.ShouldBeEmpty();
        _executor.Invocations.ShouldBeEmpty();
        _cache.Invocations.ShouldBeEmpty();
        _events.Invocations.ShouldBeEmpty();
        RejectionLogs().Count.ShouldBe(2);
        _logger.Invocations.ShouldNotContain(i => i.Method.Name == nameof(ILogger.BeginScope));
        foreach (var entry in RejectionLogs())
        {
            entry["ContractAddress"].ShouldBe(BlockedAddress.ToBase58());
        }
    }

    [Theory]
    [InlineData("executeRawTransaction")]
    [InlineData("calculateTransactionFee")]
    public async Task Address_Unknown_Fields_Cannot_Bypass_The_Same_Contract_Value(string endpoint)
    {
        var variant = Address.Parser.ParseFrom(Google.Protobuf.MessageExtensions.ToByteArray(BlockedAddress)
            .Concat(new byte[] { 0x10, 0x01 }).ToArray());
        variant.Value.ShouldBe(BlockedAddress.Value);
        variant.ToBase58().ShouldBe(BlockedAddress.ToBase58());
        variant.Equals(BlockedAddress).ShouldBeFalse();
        var exception = await Should.ThrowAsync<UserFriendlyException>(() =>
            Invoke(endpoint, CreateSignedTransaction(variant, "OtherMethod")));
        exception.Code.ShouldBe(Error.InvalidTransaction.ToString());
        _readOnly.Invocations.ShouldBeEmpty();
        _executor.Invocations.ShouldBeEmpty();
        RejectionLogs().Single()["ContractAddress"].ShouldBe(BlockedAddress.ToBase58());
    }

    [Fact]
    public async Task Rejection_Log_Omits_Method_And_Parameters()
    {
        var method = "Get\r\n" + new string('x', 200);
        const string parameters = "private-parameter-sentinel";
        await Should.ThrowAsync<UserFriendlyException>(() => Invoke("calculateTransactionFee",
            CreateSignedTransaction(BlockedAddress, method, ByteString.CopyFromUtf8(parameters))));
        var log = RejectionLogs().Single();
        log.ContainsKey("Method").ShouldBeFalse();
        log.Values.ShouldNotContain(v => v != null && v.ToString().Contains(method));
        log.Values.ShouldNotContain(v => v != null && v.ToString().Contains(parameters));
        _executor.Invocations.ShouldBeEmpty();
        _readOnly.Invocations.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("executeTransaction")]
    [InlineData("executeRawTransaction")]
    [InlineData("calculateTransactionFee")]
    public async Task Normal_Address_Still_Enters_Executor(string endpoint)
    {
        await Invoke(endpoint, CreateSignedTransaction(SampleAddress.AddressList[1], "NormalView"));
        if (endpoint == "calculateTransactionFee")
            _executor.Verify(s => s.ExecuteAsync(It.IsAny<TransactionExecutingDto>(), It.IsAny<CancellationToken>()), Times.Once);
        else
            _readOnly.Verify(s => s.ExecuteAsync(It.IsAny<IChainContext>(), It.IsAny<Transaction>(), It.IsAny<Timestamp>()), Times.Once);
        RejectionLogs().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("executeTransaction")]
    [InlineData("executeRawTransaction")]
    [InlineData("calculateTransactionFee")]
    public async Task Invalid_Encoding_Is_Not_Reported_As_Address_Rejection(string endpoint)
    {
        await Should.ThrowAsync<UserFriendlyException>(async () =>
        {
            switch (endpoint)
            {
                case "executeTransaction": await _service.ExecuteTransactionAsync(new ExecuteTransactionDto { RawTransaction = "not hex" }); break;
                case "executeRawTransaction": await _service.ExecuteRawTransactionAsync(new ExecuteRawTransactionDto { RawTransaction = "not hex", Signature = "00" }); break;
                default: await _service.CalculateTransactionFeeAsync(new CalculateTransactionFeeInput { RawTransaction = "not hex" }); break;
            }
        });
        RejectionLogs().ShouldBeEmpty();
        _readOnly.Invocations.ShouldBeEmpty();
        _executor.Invocations.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("sendTransaction")]
    [InlineData("sendRawTransaction")]
    [InlineData("sendTransactions")]
    [InlineData("sendMultiTransaction")]
    public async Task Submission_Rejects_Target_Before_Its_Descriptor_And_Publishes_Nothing(string endpoint)
    {
        var key = CryptoHelper.GenerateKeyPair();
        var tx = CreateSignedTransaction(BlockedAddress, "MissingMethod", key: key);
        var normal = CreateSignedTransaction(SampleAddress.AddressList[1], "GetContractInfo", SampleAddress.AddressList[2].ToByteString(), key);
        _readOnly.Setup(s => s.GetFileDescriptorsAsync(It.IsAny<IChainContext>(), normal.To))
            .ReturnsAsync(new[] { AElf.Standards.ACS0.Acs0Reflection.Descriptor });
        var error = await Should.ThrowAsync<UserFriendlyException>(async () =>
        {
            switch (endpoint)
            {
                case "sendTransaction": await _service.SendTransactionAsync(new SendTransactionInput { RawTransaction = tx.ToByteArray().ToHex() }); break;
                case "sendRawTransaction": await _service.SendRawTransactionAsync(new SendRawTransactionInput { Transaction = tx.ToByteArray().ToHex(), Signature = tx.Signature.ToByteArray().ToHex(), ReturnTransaction = true }); break;
                case "sendTransactions": await _service.SendTransactionsAsync(new SendTransactionsInput
                    { RawTransactions = string.Join(",", new[] { normal, tx, tx.Clone() }.Select(t => t.ToByteArray().ToHex())) }); break;
                default: await _service.SendMultiTransactionAsync(CreateMulti(normal, tx, 123)); break;
            }
        });
        error.Code.ShouldBe(Error.InvalidTransaction.ToString());
        _readOnly.Verify(s => s.GetFileDescriptorsAsync(It.IsAny<IChainContext>(), BlockedAddress), Times.Never);
        _readOnly.Verify(s => s.GetFileDescriptorsAsync(It.IsAny<IChainContext>(), normal.To),
            endpoint == "sendTransactions" || endpoint == "sendMultiTransaction" ? Times.Once() : Times.Never());
        _executor.Invocations.ShouldBeEmpty();
        _cache.Invocations.ShouldBeEmpty();
        _events.Invocations.ShouldBeEmpty();
        RejectionLogs().Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("hex", Error.InvalidTransaction)]
    [InlineData("protobuf", Error.InvalidTransaction)]
    [InlineData("fields", Error.InvalidTransaction)]
    [InlineData("method", Error.NoMatchMethodInContractAddress)]
    [InlineData("signature", Error.InvalidSignature)]
    public async Task Batch_Stops_At_First_Validation_Error(string kind, int expectedError)
    {
        var first = CreateSignedTransaction(SampleAddress.AddressList[1], "GetContractInfo", SampleAddress.AddressList[2].ToByteString());
        _readOnly.Setup(s => s.GetFileDescriptorsAsync(It.IsAny<IChainContext>(), first.To))
            .ReturnsAsync(new[] { AElf.Standards.ACS0.Acs0Reflection.Descriptor });
        if (kind == "fields") first.To = new Address();
        if (kind == "method") first.MethodName = "MissingMethod";
        if (kind == "signature") first.Signature = ByteString.Empty;
        var raw = kind == "hex" ? "not hex" : kind == "protobuf" ? "ff" : first.ToByteArray().ToHex();
        var blocked = CreateSignedTransaction(BlockedAddress, "Get");
        var error = await Should.ThrowAsync<UserFriendlyException>(() => _service.SendTransactionsAsync(
            new SendTransactionsInput { RawTransactions = raw + "," + blocked.ToByteArray().ToHex() }));
        error.Code.ShouldBe(expectedError.ToString());
        RejectionLogs().ShouldBeEmpty();
        _readOnly.Verify(s => s.GetFileDescriptorsAsync(It.IsAny<IChainContext>(), BlockedAddress), Times.Never);
        _cache.Invocations.ShouldBeEmpty();
        _events.Invocations.ShouldBeEmpty();
    }

    [Fact]
    public async Task Blocked_First_Transaction_Stops_Before_Later_Malformed_Entry()
    {
        var blocked = CreateSignedTransaction(BlockedAddress, "Get");
        var error = await Should.ThrowAsync<UserFriendlyException>(() => _service.SendTransactionsAsync(
            new SendTransactionsInput { RawTransactions = blocked.ToByteArray().ToHex() + ",not hex" }));
        error.Code.ShouldBe(Error.InvalidTransaction.ToString());
        RejectionLogs().Count.ShouldBe(1);
        _readOnly.Invocations.ShouldBeEmpty();
        _cache.Invocations.ShouldBeEmpty();
        _events.Invocations.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invalid_Gateway_Precedes_Blocked_Submission(bool gatewayContract)
    {
        var executives = new Mock<ISmartContractExecutiveService>(MockBehavior.Strict);
        var service = CreateService(ActualReadOnly(executives));
        if (gatewayContract)
            _gatewayOptions.GatewayContractAddress = BlockedAddress.ToBase58();
        else
            _gatewayOptions.GatewayAddress = SampleAddress.AddressList[0].ToBase58();
        var blocked = CreateSignedTransaction(BlockedAddress, "Get");

        var error = await Should.ThrowAsync<UserFriendlyException>(() => service.SendMultiTransactionAsync(CreateMulti(blocked, blocked.Clone(), 123)));

        error.Code.ShouldBe(Error.InvalidGatewaySignature.ToString());
        executives.Invocations.ShouldBeEmpty(); // The gateway-contract branch uses the real ReadOnly/provider skip.
        RejectionLogs().ShouldBeEmpty();
        _cache.Invocations.ShouldBeEmpty();
        _events.Invocations.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("sendTransaction")]
    [InlineData("sendRawTransaction")]
    [InlineData("sendTransactions")]
    [InlineData("sendMultiTransaction")]
    public async Task Normal_Submission_Still_Loads_Descriptors_And_Publishes(string endpoint)
    {
        _readOnly.Setup(s => s.GetFileDescriptorsAsync(It.IsAny<IChainContext>(), It.IsAny<Address>()))
            .ReturnsAsync(new[] { AElf.Standards.ACS0.Acs0Reflection.Descriptor });
        _events.Setup(s => s.PublishAsync(It.IsAny<TransactionsReceivedEvent>(), It.IsAny<bool>()))
            .Returns(Task.CompletedTask);
        var tx = CreateSignedTransaction(SampleAddress.AddressList[1], "GetContractInfo", SampleAddress.AddressList[2].ToByteString());
        switch (endpoint)
        {
            case "sendTransaction": await _service.SendTransactionAsync(new SendTransactionInput { RawTransaction = tx.ToByteArray().ToHex() }); break;
            case "sendRawTransaction": await _service.SendRawTransactionAsync(new SendRawTransactionInput { Transaction = tx.ToByteArray().ToHex(), Signature = tx.Signature.ToByteArray().ToHex() }); break;
            case "sendTransactions": await _service.SendTransactionsAsync(new SendTransactionsInput
                { RawTransactions = tx.ToByteArray().ToHex() + "," + tx.Clone().ToByteArray().ToHex() }); break;
            default: await _service.SendMultiTransactionAsync(CreateMulti(tx, tx.Clone(), 123)); break;
        }
        var count = endpoint == "sendMultiTransaction" || endpoint == "sendTransactions" ? 2 : 1;
        _cache.Verify(s => s.AddTransactionResultStatus(It.IsAny<Hash>()), Times.Exactly(count));
        _events.Verify(s => s.PublishAsync(It.Is<TransactionsReceivedEvent>(e => e.Transactions.Count() == count), It.IsAny<bool>()), Times.Once);
        _readOnly.Verify(s => s.GetFileDescriptorsAsync(It.IsAny<IChainContext>(), tx.To), Times.Exactly(count));
        RejectionLogs().ShouldBeEmpty();
    }

    [Fact]
    public async Task Multi_Transaction_Only_Checks_And_Publishes_The_Current_Chain()
    {
        _readOnly.Setup(s => s.GetFileDescriptorsAsync(It.IsAny<IChainContext>(), It.IsAny<Address>()))
            .ReturnsAsync(new[] { AElf.Standards.ACS0.Acs0Reflection.Descriptor });
        _events.Setup(s => s.PublishAsync(It.IsAny<TransactionsReceivedEvent>(), It.IsAny<bool>()))
            .Returns(Task.CompletedTask);
        var local = CreateSignedTransaction(SampleAddress.AddressList[1], "GetContractInfo", SampleAddress.AddressList[2].ToByteString());
        var foreign = local.Clone();
        foreign.To = BlockedAddress;
        await _service.SendMultiTransactionAsync(CreateMulti(local, foreign, 999));
        _events.Verify(s => s.PublishAsync(It.Is<TransactionsReceivedEvent>(e =>
            e.Transactions.Count() == 1 && e.Transactions.Single().To == local.To), It.IsAny<bool>()), Times.Once);
        _readOnly.Verify(s => s.GetFileDescriptorsAsync(It.IsAny<IChainContext>(), BlockedAddress), Times.Never);
        RejectionLogs().ShouldBeEmpty();
    }

    private static SendMultiTransactionInput CreateMulti(Transaction local, Transaction other, int otherChainId)
    {
        var multi = new MultiTransaction();
        multi.Transactions.Add(new TransactionAndChainId { ChainId = 123, Transaction = local });
        multi.Transactions.Add(new TransactionAndChainId { ChainId = otherChainId, Transaction = other });
        var gateway = CryptoHelper.GenerateKeyPair();
        multi.Signature = ByteString.CopyFrom(CryptoHelper.SignWithPrivateKey(gateway.PrivateKey, multi.GetHash().ToByteArray()));
        return new SendMultiTransactionInput { RawTransactions = multi.ToByteArray().ToHex() };
    }

    private async Task Invoke(string endpoint, Transaction tx)
    {
        switch (endpoint)
        {
            case "executeTransaction": await _service.ExecuteTransactionAsync(new ExecuteTransactionDto { RawTransaction = tx.ToByteArray().ToHex() }); break;
            case "executeRawTransaction": await _service.ExecuteRawTransactionAsync(new ExecuteRawTransactionDto { RawTransaction = tx.ToByteArray().ToHex(), Signature = tx.Signature.ToByteArray().ToHex() }); break;
            default: await _service.CalculateTransactionFeeAsync(new CalculateTransactionFeeInput { RawTransaction = tx.ToByteArray().ToHex() }); break;
        }
    }

    private static Transaction CreateSignedTransaction(Address address, string method, ByteString parameters = null,
        ECKeyPair key = null)
    {
        key ??= CryptoHelper.GenerateKeyPair();
        var tx = new Transaction
        {
            From = Address.FromPublicKey(key.PublicKey), To = address, MethodName = method,
            Params = parameters ?? ByteString.Empty, RefBlockNumber = 1, RefBlockPrefix = ByteString.CopyFrom(new byte[4])
        };
        tx.Signature = ByteString.CopyFrom(CryptoHelper.SignWithPrivateKey(key.PrivateKey, tx.GetHash().ToByteArray()));
        return tx;
    }

    private List<Dictionary<string, object>> RejectionLogs() => _logger.Invocations
        .Where(i => i.Method.Name == nameof(ILogger.Log) && (LogLevel)i.Arguments[0] == LogLevel.Warning)
        .Select(i => i.Arguments[2])
        .OfType<IEnumerable<KeyValuePair<string, object>>>()
        .Where(s => s.Any(p => p.Key == "ContractAddress"))
        .Select(s => s.ToDictionary(p => p.Key, p => p.Value)).ToList();
}
