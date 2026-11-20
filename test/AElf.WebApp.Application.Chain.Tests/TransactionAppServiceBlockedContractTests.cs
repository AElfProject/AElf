using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AElf.Cryptography;
using AElf.Kernel;
using AElf.Kernel.Blockchain.Application;
using AElf.Kernel.SmartContract.Application;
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
    private readonly Mock<ITransactionReadOnlyExecutionService> _readOnly = new();
    private readonly Mock<IPlainTransactionExecutingService> _executor = new();
    private readonly Mock<ITransactionResultStatusCacheProvider> _cache = new();
    private readonly Mock<ILocalEventBus> _events = new();
    private readonly Mock<ILogger<TransactionAppService>> _logger = new();
    private readonly TransactionAppService _service;

    public TransactionAppServiceBlockedContractTests()
    {
        var blockchain = new Mock<IBlockchainService>();
        blockchain.Setup(s => s.GetChainId()).Returns(123);
        blockchain.Setup(s => s.GetChainAsync()).ReturnsAsync(new AElf.Kernel.Chain
        {
            Id = 123, BestChainHash = Hash.Empty, BestChainHeight = 1
        });
        var options = new Mock<IOptionsMonitor<WebAppOptions>>();
        options.SetupGet(o => o.CurrentValue).Returns(new WebAppOptions());
        var multiOptions = new Mock<IOptionsSnapshot<MultiTransactionOptions>>();
        multiOptions.SetupGet(o => o.Value).Returns(new MultiTransactionOptions());
        _readOnly.Setup(s => s.ExecuteAsync(It.IsAny<IChainContext>(), It.IsAny<Transaction>(), It.IsAny<Timestamp>()))
            .ReturnsAsync(new TransactionTrace { ExecutionStatus = ExecutionStatus.Executed });
        _readOnly.Setup(s => s.GetFileDescriptorsAsync(It.IsAny<IChainContext>(), It.IsAny<Address>()))
            .ReturnsAsync(Array.Empty<FileDescriptor>());
        _executor.Setup(s => s.ExecuteAsync(It.IsAny<TransactionExecutingDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ExecutionReturnSet>
            {
                new() { Status = TransactionResultStatus.Mined, TransactionResult = new TransactionResult() }
            });
        _service = new TransactionAppService(_readOnly.Object, blockchain.Object,
            Mock.Of<IObjectMapper<ChainApplicationWebAppAElfModule>>(), _cache.Object, _executor.Object,
            options.Object, multiOptions.Object) { Logger = _logger.Object, LocalEventBus = _events.Object };
    }

    [Theory]
    [InlineData("executeTransaction", "Get")]
    [InlineData("executeTransaction", "OtherMethod")]
    [InlineData("executeTransaction", "MissingMethod")]
    [InlineData("executeRawTransaction", "Get")]
    [InlineData("executeRawTransaction", "OtherMethod")]
    [InlineData("executeRawTransaction", "MissingMethod")]
    [InlineData("calculateTransactionFee", "Get")]
    [InlineData("calculateTransactionFee", "OtherMethod")]
    [InlineData("calculateTransactionFee", "MissingMethod")]
    public async Task All_Execution_Rpcs_Reject_All_Methods_Before_Execution(string endpoint, string method)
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
            entry["Method"].ShouldBe(method);
            entry["TransactionId"].ShouldNotBeNull();
            entry["ContractAddress"].ShouldBe(BlockedAddress.ToBase58());
            entry["Endpoint"].ShouldBe(endpoint);
        }
    }

    [Theory]
    [InlineData("executeTransaction")]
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
    public async Task Rejection_Log_Bounds_Untrusted_Method_And_Omits_Parameters()
    {
        var method = "Get\r\n" + new string('x', 200);
        const string parameters = "private-parameter-sentinel";
        await Should.ThrowAsync<UserFriendlyException>(() => Invoke("calculateTransactionFee",
            CreateSignedTransaction(BlockedAddress, method, ByteString.CopyFromUtf8(parameters))));
        var log = RejectionLogs().Single();
        log["Method"].ShouldBe(method.Substring(0, 128).Replace('\r', ' ').Replace('\n', ' '));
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
    public async Task Submission_Rejects_Before_Descriptors_Cache_And_Publication(string endpoint)
    {
        var tx = CreateSignedTransaction(BlockedAddress, "MissingMethod");
        await Should.ThrowAsync<UserFriendlyException>(async () =>
        {
            switch (endpoint)
            {
                case "sendTransaction": await _service.SendTransactionAsync(new SendTransactionInput { RawTransaction = tx.ToByteArray().ToHex() }); break;
                case "sendRawTransaction": await _service.SendRawTransactionAsync(new SendRawTransactionInput { Transaction = tx.ToByteArray().ToHex(), Signature = tx.Signature.ToByteArray().ToHex(), ReturnTransaction = true }); break;
                case "sendTransactions":
                    var normal = CreateSignedTransaction(SampleAddress.AddressList[1], "NormalView");
                    await _service.SendTransactionsAsync(new SendTransactionsInput { RawTransactions = normal.ToByteArray().ToHex() + "," + tx.ToByteArray().ToHex() + "," + tx.ToByteArray().ToHex() }); break;
                default:
                    var multi = new MultiTransaction();
                    multi.Transactions.Add(new TransactionAndChainId { ChainId = 123, Transaction = tx });
                    multi.Transactions.Add(new TransactionAndChainId { ChainId = 123, Transaction = tx.Clone() });
                    var gateway = CryptoHelper.GenerateKeyPair();
                    multi.Signature = ByteString.CopyFrom(CryptoHelper.SignWithPrivateKey(gateway.PrivateKey, multi.GetHash().ToByteArray()));
                    await _service.SendMultiTransactionAsync(new SendMultiTransactionInput { RawTransactions = multi.ToByteArray().ToHex() }); break;
            }
        });
        _readOnly.Invocations.ShouldBeEmpty();
        _executor.Invocations.ShouldBeEmpty();
        _cache.Invocations.ShouldBeEmpty();
        _events.Invocations.ShouldBeEmpty();
        RejectionLogs().Count.ShouldBe(endpoint == "sendTransactions" || endpoint == "sendMultiTransaction" ? 2 : 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Malformed_Batch_Still_Logs_Every_Parsed_Blocked_Target(bool malformedFirst)
    {
        var blocked = CreateSignedTransaction(BlockedAddress, "Get").ToByteArray().ToHex();
        var other = CreateSignedTransaction(BlockedAddress, "OtherMethod").ToByteArray().ToHex();
        var normal = CreateSignedTransaction(SampleAddress.AddressList[1], "View").ToByteArray().ToHex();
        var raw = malformedFirst ? new[] { "not hex", blocked, normal, other } : new[] { blocked, "not hex", other };
        var exception = await Should.ThrowAsync<UserFriendlyException>(() => _service.SendTransactionsAsync(
            new SendTransactionsInput { RawTransactions = string.Join(",", raw) }));
        exception.Code.ShouldBe(Error.InvalidTransaction.ToString());
        _readOnly.Invocations.ShouldBeEmpty();
        _executor.Invocations.ShouldBeEmpty();
        _cache.Invocations.ShouldBeEmpty();
        _events.Invocations.ShouldBeEmpty();
        RejectionLogs().Count.ShouldBe(2);
        RejectionLogs().Select(e => (int)e["BatchIndex"]).ShouldBe(malformedFirst ? new[] { 1, 3 } : new[] { 0, 2 });
        RejectionLogs().ShouldAllBe(e => Equals(e["Endpoint"], "sendTransactions"));
    }

    [Fact]
    public async Task Parsed_Blocked_Targets_Are_Logged_Even_When_Another_Address_Field_Is_Invalid()
    {
        var invalidFrom = CreateSignedTransaction(BlockedAddress, "Get");
        invalidFrom.From = new Address();
        var invalidTo = CreateSignedTransaction(SampleAddress.AddressList[1], "View");
        invalidTo.To = new Address();
        var blocked = CreateSignedTransaction(BlockedAddress, "OtherMethod");
        var exception = await Should.ThrowAsync<UserFriendlyException>(() => _service.SendTransactionsAsync(
            new SendTransactionsInput
            {
                RawTransactions = string.Join(",", new[] { invalidFrom, invalidTo, blocked }
                    .Select(t => t.ToByteArray().ToHex()))
            }));
        exception.Code.ShouldBe(Error.InvalidTransaction.ToString());
        _readOnly.Invocations.ShouldBeEmpty();
        _executor.Invocations.ShouldBeEmpty();
        _cache.Invocations.ShouldBeEmpty();
        _events.Invocations.ShouldBeEmpty();
        RejectionLogs().Select(e => (int)e["BatchIndex"]).ShouldBe(new[] { 0, 2 });
        RejectionLogs().ShouldAllBe(e => (string)e["ContractAddress"] == BlockedAddress.ToBase58());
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
            case "sendTransactions": await _service.SendTransactionsAsync(new SendTransactionsInput { RawTransactions = tx.ToByteArray().ToHex() }); break;
            default: await _service.SendMultiTransactionAsync(CreateMulti(tx, tx.Clone(), 123)); break;
        }
        var count = endpoint == "sendMultiTransaction" ? 2 : 1;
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

    private static Transaction CreateSignedTransaction(Address address, string method, ByteString parameters = null)
    {
        var key = CryptoHelper.GenerateKeyPair();
        var tx = new Transaction
        {
            From = Address.FromPublicKey(key.PublicKey), To = address, MethodName = method,
            Params = parameters ?? ByteString.Empty, RefBlockNumber = 1, RefBlockPrefix = ByteString.CopyFrom(new byte[4])
        };
        tx.Signature = ByteString.CopyFrom(CryptoHelper.SignWithPrivateKey(key.PrivateKey, tx.GetHash().ToByteArray()));
        return tx;
    }

    private List<Dictionary<string, object>> RejectionLogs() => _logger.Invocations
        .Where(i => i.Method.Name == nameof(ILogger.Log))
        .Select(i => i.Arguments[2])
        .OfType<IEnumerable<KeyValuePair<string, object>>>()
        .Where(s => s.Any(p => p.Key == "{OriginalFormat}" && p.Value.ToString().Contains("RpcRequestRejected")))
        .Select(s => s.ToDictionary(p => p.Key, p => p.Value)).ToList();
}
