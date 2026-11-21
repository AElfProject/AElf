using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AElf.Cryptography;
using AElf.Kernel;
using AElf.Kernel.Account.Application;
using AElf.Kernel.Blockchain.Application;
using AElf.Kernel.SmartContract;
using AElf.Kernel.SmartContract.Application;
using AElf.Kernel.SmartContract.Infrastructure;
using AElf.Kernel.TransactionPool;
using AElf.OS;
using AElf.Types;
using AElf.WebApp.Application.Chain.Dto;
using AElf.WebApp.Application.Chain.Infrastructure;
using Google.Protobuf;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Volo.Abp;
using Volo.Abp.EventBus.Local;
using Xunit;
using Xunit.Abstractions;

namespace AElf.WebApp.Application.Chain.Tests;

// The existing WebApp host supplies the real chain, account, options, mapping, caches,
// event bus, registration/pool and execution services. No application service is hand-built.
public abstract class RpcSafetyTestBase : WebAppTestBase
{
    protected static readonly Address BlockedAddress =
        Address.FromBase58("tHjyUJyDGoipsHXDV4WsV7KT8mwqZus4CxTb2Vb2G7VePef7g");
    protected RpcSafetyTestBase(ITestOutputHelper output) : base(output) { }
    protected OSTestHelper Helper => GetRequiredService<OSTestHelper>();
    protected Address Zero => GetRequiredService<ISmartContractAddressService>().GetZeroSmartContractAddress();
    protected ITransactionAppService Service => GetRequiredService<ITransactionAppService>();
    protected ITransactionResultStatusCacheProvider Cache => GetRequiredService<ITransactionResultStatusCacheProvider>();

    protected async Task<Transaction> SignedAsync(Address target, string method, ByteString parameters = null)
    {
        var account = GetRequiredService<IAccountService>();
        var context = await Helper.GetChainContextAsync();
        var tx = new Transaction { From = await account.GetAccountAsync(), To = target, MethodName = method,
            Params = parameters ?? ByteString.Empty, RefBlockNumber = context.BlockHeight,
            RefBlockPrefix = BlockHelper.GetRefBlockPrefix(context.BlockHash) };
        tx.Signature = ByteString.CopyFrom(await account.SignAsync(tx.GetHash().ToByteArray()));
        return tx;
    }

    // Only the forbidden target's executive is probed. Its descriptors come from the existing
    // benign Genesis contract; the real executive service must acquire and return it normally.
    protected async Task<Mock<IExecutive>> PrepareTargetAsync(Address target)
    {
        var context = await Helper.GetChainContextAsync();
        var registrations = GetRequiredService<ISmartContractRegistrationProvider>();
        var registration = await registrations.GetSmartContractRegistrationAsync(context, Zero)
            ?? GetRequiredService<IDefaultContractZeroCodeProvider>().DefaultContractZeroRegistration;
        var executives = GetRequiredService<ISmartContractExecutiveService>();
        var actual = await executives.GetExecutiveAsync(context, Zero);
        var probe = new Mock<IExecutive>(MockBehavior.Strict);
        probe.SetupGet(e => e.ContractHash).Returns(registration.CodeHash);
        probe.SetupProperty(e => e.LastUsedTime);
        probe.SetupGet(e => e.Descriptors).Returns(actual.Descriptors);
        probe.Setup(e => e.GetFileDescriptors()).Returns(actual.GetFileDescriptors());
        probe.Setup(e => e.GetFileDescriptorSet()).Returns(actual.GetFileDescriptorSet());
        await executives.PutExecutiveAsync(context, Zero, actual);
        await registrations.SetSmartContractRegistrationAsync(context, target, registration);
        GetRequiredService<ISmartContractExecutiveProvider>().GetPool(target).Add(probe.Object);
        return probe;
    }

    protected SendMultiTransactionInput Multi(Transaction first, Transaction second, int secondChain)
    {
        var multi = new MultiTransaction();
        multi.Transactions.Add(new TransactionAndChainId { ChainId = GetRequiredService<IBlockchainService>().GetChainId(), Transaction = first });
        multi.Transactions.Add(new TransactionAndChainId { ChainId = secondChain, Transaction = second });
        var key = CryptoHelper.GenerateKeyPair();
        multi.Signature = ByteString.CopyFrom(CryptoHelper.SignWithPrivateKey(key.PrivateKey, multi.GetHash().ToByteArray()));
        return new SendMultiTransactionInput { RawTransactions = multi.ToByteArray().ToHex() };
    }
}

[Collection(nameof(ContractQueryAppServiceSafetyCollection))]
public class TransactionAppServiceBlockedContractTests : RpcSafetyTestBase
{
    public TransactionAppServiceBlockedContractTests(ITestOutputHelper output) : base(output) { }

    [Theory]
    [InlineData("Get", false)]
    [InlineData("OtherMethod", false)]
    [InlineData("MissingMethod", false)]
    [InlineData("OtherMethod", true)]
    public async Task Execute_Preserves_Synthetic_Response_Without_Acquiring_Executive(string method, bool unknownFields)
    {
        var target = unknownFields ? Address.Parser.ParseFrom(Google.Protobuf.MessageExtensions.ToByteArray(BlockedAddress)
            .Concat(new byte[] { 0x10, 0x01 }).ToArray()) : BlockedAddress;
        target.Value.ShouldBe(BlockedAddress.Value);
        if (unknownFields) target.Equals(BlockedAddress).ShouldBeFalse();
        var tx = await SignedAsync(target, method);
        (await Service.ExecuteTransactionAsync(new ExecuteTransactionDto { RawTransaction = tx.ToByteArray().ToHex() })).ShouldBeEmpty();
        GetRequiredService<ISmartContractExecutiveProvider>().GetExecutivePools().ContainsKey(target).ShouldBeFalse();
    }

    [Theory]
    [InlineData("GetContractInfo", false)]
    [InlineData("GetContractInfo", true)]
    [InlineData("MissingMethod", false)]
    public async Task Raw_Preserves_Synthetic_Descriptor_Decoding_And_Fallback(string method, bool unknownFields)
    {
        var target = unknownFields ? Address.Parser.ParseFrom(Google.Protobuf.MessageExtensions.ToByteArray(BlockedAddress)
            .Concat(new byte[] { 0x10, 0x01 }).ToArray()) : BlockedAddress;
        var probe = await PrepareTargetAsync(target);
        var tx = await SignedAsync(target, method);
        var result = await Service.ExecuteRawTransactionAsync(new ExecuteRawTransactionDto
            { RawTransaction = tx.ToByteArray().ToHex(), Signature = tx.Signature.ToByteArray().ToHex() });
        result.ShouldBe(method == "MissingMethod" ? string.Empty : JsonFormatter.ToDiagnosticString(new AElf.Standards.ACS0.ContractInfo()));
        probe.Verify(e => e.ApplyAsync(It.IsAny<ITransactionContext>()), Times.Never);
        probe.Verify(e => e.GetFileDescriptors(), Times.Once);
        GetRequiredService<ISmartContractExecutiveProvider>().GetPool(target).Single().ShouldBeSameAs(probe.Object);
    }

    [Theory]
    [InlineData("Get", false)]
    [InlineData("OtherMethod", false)]
    [InlineData("MissingMethod", false)]
    [InlineData("OtherMethod", true)]
    public async Task Fee_Uses_Real_Executor_Without_Applying_Target(string method, bool unknownFields)
    {
        var target = unknownFields ? Address.Parser.ParseFrom(Google.Protobuf.MessageExtensions.ToByteArray(BlockedAddress)
            .Concat(new byte[] { 0x10, 0x01 }).ToArray()) : BlockedAddress;
        var probe = await PrepareTargetAsync(target);
        var tx = await SignedAsync(target, method);
        var result = await Service.CalculateTransactionFeeAsync(new CalculateTransactionFeeInput { RawTransaction = tx.ToByteArray().ToHex() });
        result.Success.ShouldBeTrue();
        result.Error.ShouldBeNull();
        probe.Verify(e => e.ApplyAsync(It.IsAny<ITransactionContext>()), Times.Never);
        GetRequiredService<ISmartContractExecutiveProvider>().GetPool(target).Single().ShouldBeSameAs(probe.Object);
    }

    [Fact]
    public async Task Normal_Address_Return_And_Fee_Failure_Are_Preserved()
    {
        var tx = await SignedAsync(Zero, "GetSmartContractRegistrationByAddress", Zero.ToByteString());
        var result = await Service.ExecuteTransactionAsync(new ExecuteTransactionDto { RawTransaction = tx.ToByteArray().ToHex() });
        SmartContractRegistration.Parser.ParseFrom(ByteArrayHelper.HexStringToByteArray(result)).Code.ShouldNotBeEmpty();
        var missing = await SignedAsync(Zero, "MissingMethod");
        var fee = await Service.CalculateTransactionFeeAsync(new CalculateTransactionFeeInput { RawTransaction = missing.ToByteArray().ToHex() });
        fee.Success.ShouldBeFalse();
        fee.Error.ShouldContain("MissingMethod");
    }

    [Theory]
    [InlineData("executeTransaction")]
    [InlineData("executeRawTransaction")]
    [InlineData("calculateTransactionFee")]
    public async Task Invalid_Encoding_Preserves_Original_Error(string endpoint)
    {
        var error = await Should.ThrowAsync<UserFriendlyException>(async () =>
        {
            if (endpoint == "executeTransaction") await Service.ExecuteTransactionAsync(new ExecuteTransactionDto { RawTransaction = "not hex" });
            else if (endpoint == "executeRawTransaction") await Service.ExecuteRawTransactionAsync(new ExecuteRawTransactionDto { RawTransaction = "not hex", Signature = "00" });
            else await Service.CalculateTransactionFeeAsync(new CalculateTransactionFeeInput { RawTransaction = "not hex" });
        });
        error.Code.ShouldBe(Error.InvalidParams.ToString());
    }

    [Theory]
    [InlineData("sendTransaction", false)]
    [InlineData("sendRawTransaction", false)]
    [InlineData("sendTransactions", false)]
    [InlineData("sendMultiTransaction", false)]
    [InlineData("sendTransaction", true)]
    [InlineData("sendRawTransaction", true)]
    [InlineData("sendTransactions", true)]
    [InlineData("sendMultiTransaction", true)]
    public async Task Valid_Submission_Uses_Descriptors_And_Real_Cache_And_EventBus(string endpoint, bool blocked)
    {
        var target = blocked ? BlockedAddress : Zero;
        var probe = blocked ? await PrepareTargetAsync(target) : null;
        var tx = await SignedAsync(target, "GetContractInfo", Zero.ToByteString());
        var second = await SignedAsync(target, "GetContractInfo", BlockedAddress.ToByteString());
        var received = new List<Transaction>();
        using var subscription = GetRequiredService<ILocalEventBus>().Subscribe<TransactionsReceivedEvent>(e =>
        { received.AddRange(e.Transactions); return Task.CompletedTask; });
        var chainId = GetRequiredService<IBlockchainService>().GetChainId();
        if (endpoint == "sendTransaction")
            (await Service.SendTransactionAsync(new SendTransactionInput { RawTransaction = tx.ToByteArray().ToHex() })).TransactionId.ShouldBe(tx.GetHash().ToHex());
        else if (endpoint == "sendRawTransaction")
        {
            var output = await Service.SendRawTransactionAsync(new SendRawTransactionInput
                { Transaction = tx.ToByteArray().ToHex(), Signature = tx.Signature.ToByteArray().ToHex(), ReturnTransaction = true });
            output.Transaction.Params.ShouldBe(JsonFormatter.ToDiagnosticString(Zero));
        }
        else if (endpoint == "sendTransactions")
            (await Service.SendTransactionsAsync(new SendTransactionsInput { RawTransactions = tx.ToByteArray().ToHex() + "," + second.ToByteArray().ToHex() }))
                .ShouldBe(new[] { tx.GetHash().ToHex(), second.GetHash().ToHex() });
        else (await Service.SendMultiTransactionAsync(Multi(tx, second, chainId))).TransactionIds
                .ShouldBe(new[] { tx.GetHash().ToHex(), second.GetHash().ToHex() });
        received.Count.ShouldBe(endpoint == "sendTransactions" || endpoint == "sendMultiTransaction" ? 2 : 1);
        Cache.GetTransactionResultStatus(tx.GetHash()).ShouldNotBeNull();
        if (received.Count == 2) Cache.GetTransactionResultStatus(second.GetHash()).ShouldNotBeNull();
        probe?.Verify(e => e.ApplyAsync(It.IsAny<ITransactionContext>()), Times.Never);
    }

    [Theory]
    [InlineData("hex", Error.InvalidTransaction)]
    [InlineData("protobuf", Error.InvalidTransaction)]
    [InlineData("fields", Error.InvalidTransaction)]
    [InlineData("method", Error.NoMatchMethodInContractAddress)]
    [InlineData("signature", Error.InvalidSignature)]
    public async Task Batch_Stops_At_First_Error_Without_Cache_Or_Publication(string kind, int expected)
    {
        var first = await SignedAsync(Zero, "GetContractInfo", Zero.ToByteString());
        if (kind == "fields") first.To = new Address();
        if (kind == "method") first.MethodName = "MissingMethod";
        if (kind == "signature") first.Signature = ByteString.Empty;
        var raw = kind == "hex" ? "not hex" : kind == "protobuf" ? "ff" : first.ToByteArray().ToHex();
        var later = await SignedAsync(BlockedAddress, "Get");
        var received = new List<Transaction>();
        using var subscription = GetRequiredService<ILocalEventBus>().Subscribe<TransactionsReceivedEvent>(e =>
        { received.AddRange(e.Transactions); return Task.CompletedTask; });
        var error = await Should.ThrowAsync<UserFriendlyException>(() => Service.SendTransactionsAsync(new SendTransactionsInput
            { RawTransactions = raw + "," + later.ToByteArray().ToHex() }));
        error.Code.ShouldBe(expected.ToString());
        received.ShouldBeEmpty();
        Cache.GetTransactionResultStatus(first.GetHash()).ShouldBeNull();
        Cache.GetTransactionResultStatus(later.GetHash()).ShouldBeNull();
        GetRequiredService<ISmartContractExecutiveProvider>().GetExecutivePools().ContainsKey(BlockedAddress).ShouldBeFalse();
    }

    [Fact]
    public async Task Later_Descriptor_Failure_Discards_Whole_Batch_And_Precedes_Later_Bad_Encoding()
    {
        var probe = await PrepareTargetAsync(BlockedAddress);
        var normal = await SignedAsync(Zero, "GetContractInfo", Zero.ToByteString());
        var missing = await SignedAsync(BlockedAddress, "MissingMethod");
        var received = new List<Transaction>();
        using var subscription = GetRequiredService<ILocalEventBus>().Subscribe<TransactionsReceivedEvent>(e =>
        { received.AddRange(e.Transactions); return Task.CompletedTask; });
        var error = await Should.ThrowAsync<UserFriendlyException>(() => Service.SendTransactionsAsync(new SendTransactionsInput
            { RawTransactions = normal.ToByteArray().ToHex() + "," + missing.ToByteArray().ToHex() + ",not hex" }));
        error.Code.ShouldBe(Error.NoMatchMethodInContractAddress.ToString());
        received.ShouldBeEmpty();
        Cache.GetTransactionResultStatus(normal.GetHash()).ShouldBeNull();
        Cache.GetTransactionResultStatus(missing.GetHash()).ShouldBeNull();
        probe.Verify(e => e.GetFileDescriptors(), Times.Once);
        probe.Verify(e => e.ApplyAsync(It.IsAny<ITransactionContext>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invalid_Gateway_Precedes_Target_Descriptor_Validation(bool contract)
    {
        var options = GetRequiredService<IOptionsSnapshot<MultiTransactionOptions>>().Value;
        if (contract) options.GatewayContractAddress = BlockedAddress.ToBase58();
        else options.GatewayAddress = SampleAddress.AddressList[0].ToBase58();
        var tx = await SignedAsync(BlockedAddress, "MissingMethod");
        var error = await Should.ThrowAsync<UserFriendlyException>(() => Service.SendMultiTransactionAsync(Multi(tx, tx.Clone(), GetRequiredService<IBlockchainService>().GetChainId())));
        error.Code.ShouldBe(Error.InvalidGatewaySignature.ToString());
        Cache.GetTransactionResultStatus(tx.GetHash()).ShouldBeNull();
        GetRequiredService<ISmartContractExecutiveProvider>().GetExecutivePools().ContainsKey(BlockedAddress).ShouldBeFalse();
    }

    [Fact]
    public async Task Multi_Transaction_Filters_Foreign_Chain()
    {
        var local = await SignedAsync(Zero, "GetContractInfo", Zero.ToByteString());
        var foreign = await SignedAsync(BlockedAddress, "MissingMethod");
        var output = await Service.SendMultiTransactionAsync(Multi(local, foreign, GetRequiredService<IBlockchainService>().GetChainId() + 1));
        output.TransactionIds.ShouldBe(new[] { local.GetHash().ToHex() });
        Cache.GetTransactionResultStatus(foreign.GetHash()).ShouldBeNull();
        GetRequiredService<ISmartContractExecutiveProvider>().GetExecutivePools().ContainsKey(BlockedAddress).ShouldBeFalse();
    }
}
