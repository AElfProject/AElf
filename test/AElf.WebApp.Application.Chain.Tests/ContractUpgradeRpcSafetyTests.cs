using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Threading.Tasks;
using AElf.Contracts.Genesis;
using AElf.Cryptography;
using AElf.Kernel;
using AElf.Kernel.Blockchain.Application;
using AElf.Kernel.FeatureDisable.Core;
using AElf.Kernel.SmartContract;
using AElf.Kernel.SmartContract.Application;
using AElf.Kernel.SmartContract.Infrastructure;
using AElf.Kernel.TransactionPool;
using AElf.Runtime.CSharp;
using AElf.Standards.ACS0;
using AElf.Types;
using AElf.WebApp.Application.Chain.Dto;
using AElf.WebApp.Application.Chain.Infrastructure;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Volo.Abp;
using Volo.Abp.ObjectMapping;
using Xunit;
using ContractServiceDescriptor = Google.Protobuf.Reflection.ServiceDescriptor;

namespace AElf.WebApp.Application.Chain.Tests;

// These are RPC application-service entry tests. Both execution services and the existing Zero
// executive are real. The bridge supplies controlled chain state and delegates version checks to
// the real SmartContractService. This does not exercise HTTP model binding or production balances.
public class ContractUpgradeRpcSafetyTests
{
    [Theory]
    [InlineData("executeTransaction", "ProposeUpdateContract")]
    [InlineData("executeRawTransaction", "ProposeUpdateContract")]
    [InlineData("calculateTransactionFee", "ProposeUpdateContract")]
    [InlineData("executeTransaction", "UpdateUserSmartContract")]
    [InlineData("executeRawTransaction", "UpdateUserSmartContract")]
    [InlineData("calculateTransactionFee", "UpdateUserSmartContract")]
    public async Task Upgrade_Rpcs_Reach_Real_Version_Check_Without_Running_Submitted_Code(
        string endpoint, string method)
    {
        foreach (var version in new[] { new Version(2, 0, 0, 0), new Version(1, 0, 0, 0), new Version(0, 9, 0, 0) })
        {
            var fixture = new UpgradeFixture();
            var expected = version > new Version(1, 0, 0, 0);
            var code = AssemblyBytes(version);
            var transaction = fixture.CreateTransaction(method, code);

            var accepted = await fixture.Invoke(endpoint, transaction);

            accepted.ShouldBe(expected);
            // A permission/fee/registration failure cannot satisfy these assertions.
            fixture.VersionChecks.ShouldBe(1);
            fixture.CheckedPreviousVersion.ShouldBe("1.0.0.0");
            fixture.CheckedCode.ShouldBe(ByteString.CopyFrom(code));
            fixture.VersionAccepted.ShouldBe(expected);
            fixture.Runner.Verify(r => r.RunAsync(It.IsAny<SmartContractRegistration>()), Times.Never);
            fixture.Executives.Verify(s => s.GetExecutiveAsync(It.IsAny<IChainContext>(), fixture.ZeroAddress),
                Times.AtLeastOnce);
            fixture.PrePluginCalls.ShouldBe(endpoint == "calculateTransactionFee" ? 1 : 0);

            var events = fixture.Logs.Where(l => l.Fields.TryGetValue("{OriginalFormat}", out var format) &&
                format.ToString().Contains("ContractVersionRead")).ToList();
            events.Count.ShouldBe(2);
            events.ShouldAllBe(l => l.Level == LogLevel.Information &&
                Equals(l.Fields["CodeHash"], HashHelper.ComputeFrom(code).ToHex()) &&
                Equals(l.Fields["ReadMethod"], "read_static_metadata"));
            events.ShouldContain(l => Equals(l.Fields["Stage"], "assembly_version") &&
                Equals(l.Fields["ContractVersion"], version.ToString()) && Equals(l.Fields["Result"], "read"));
            events.ShouldContain(l => Equals(l.Fields["Stage"], "version_comparison") &&
                Equals(l.Fields["Result"], expected ? "subsequent" : "not_subsequent"));
            if (!accepted)
                fixture.LastError.ShouldContain("lower than the effective version");
        }
    }

    [Fact]
    public async Task Repeated_Simulation_Uses_Independent_Request_Ids_And_Correlated_Version_Logs()
    {
        var fixture = new UpgradeFixture();
        var transaction = fixture.CreateTransaction("ProposeUpdateContract", AssemblyBytes(new Version(2, 0, 0, 0)));
        (await fixture.Invoke("executeTransaction", transaction)).ShouldBeTrue();
        (await fixture.Invoke("executeTransaction", transaction)).ShouldBeTrue();
        fixture.VersionChecks.ShouldBe(2);
        fixture.Runner.Verify(r => r.RunAsync(It.IsAny<SmartContractRegistration>()), Times.Never);
        var reads = fixture.Logs.Where(l => l.Fields.TryGetValue("Stage", out var stage) &&
            Equals(stage, "assembly_version")).ToList();
        reads.Count.ShouldBe(2);
        reads.ShouldAllBe(l => l.Fields.ContainsKey("RequestId") &&
            Equals(l.Fields["TransactionId"], transaction.GetHash().ToHex()));
        reads.Select(l => l.Fields["RequestId"]).Distinct().Count().ShouldBe(2);
    }

    private sealed class UpgradeFixture
    {
        private const int ProbeCategory = 9123;
        private readonly AElf.Cryptography.ECDSA.ECKeyPair _key = CryptoHelper.GenerateKeyPair();
        private readonly Address _target = SampleAddress.AddressList[2];
        private readonly TransactionAppService _service;
        public Address ZeroAddress { get; } = SampleAddress.AddressList[0];
        public Mock<ISmartContractRunner> Runner { get; } = new();
        public Mock<ISmartContractExecutiveService> Executives { get; } = new();
        public List<LogEntry> Logs { get; } = new();
        public int VersionChecks { get; private set; }
        public int PrePluginCalls { get; private set; }
        public string CheckedPreviousVersion { get; private set; }
        public ByteString CheckedCode { get; private set; }
        public bool VersionAccepted { get; private set; }
        public string LastError { get; private set; }

        public UpgradeFixture()
        {
            var scopes = new LoggerExternalScopeProvider();
            Runner.SetupGet(r => r.Category).Returns(ProbeCategory);
            Runner.Setup(r => r.RunAsync(It.IsAny<SmartContractRegistration>()))
                .Throws(new InvalidOperationException("SUBMITTED_CODE_RUNNER_PROBE: no executive may be created."));
            var versions = new SmartContractService(new SmartContractRunnerContainer(new[] { Runner.Object }))
            {
                Logger = new CaptureLogger<SmartContractService>(Logs, scopes)
            };
            var bridge = new Mock<IHostSmartContractBridgeContext>();
            bridge.SetupProperty(c => c.TransactionContext);
            bridge.SetupGet(c => c.Self).Returns(() => bridge.Object.TransactionContext.Transaction.To);
            bridge.SetupGet(c => c.Sender).Returns(() => bridge.Object.TransactionContext.Transaction.From);
            bridge.SetupGet(c => c.Origin).Returns(() => bridge.Object.TransactionContext.Origin);
            bridge.SetupGet(c => c.Transaction).Returns(() => bridge.Object.TransactionContext.Transaction);
            bridge.SetupGet(c => c.TransactionId).Returns(() => bridge.Object.TransactionContext.Trace.TransactionId);
            bridge.SetupGet(c => c.OriginTransactionId).Returns(() => bridge.Object.TransactionContext.OriginTransactionId);
            bridge.SetupGet(c => c.CurrentBlockTime).Returns(() => bridge.Object.TransactionContext.CurrentBlockTime);
            bridge.SetupGet(c => c.CurrentHeight).Returns(() => bridge.Object.TransactionContext.BlockHeight);
            bridge.SetupGet(c => c.ChainId).Returns(123);
            var state = new Mock<IStateProvider>();
            state.Setup(s => s.Get(It.IsAny<StatePath>())).Returns<StatePath>(path =>
            {
                if (path.Parts.Count == 2 && path.Parts[0] == "ContractInfos" && path.Parts[1] == _target.ToString())
                    return new ContractInfo
                    {
                        Author = Address.FromPublicKey(_key.PublicKey),
                        Deployer = Address.FromPublicKey(_key.PublicKey),
                        Category = ProbeCategory,
                        ContractVersion = "1.0.0.0",
                        CodeHash = HashHelper.ComputeFrom("existing-benign-contract"),
                        SerialNumber = 1
                    }.ToByteArray();
                if (path.Parts.Count == 1 && (path.Parts[0] == "ContractDeploymentController" ||
                                             path.Parts[0] == "CodeCheckController"))
                    return new AuthorityInfo
                    {
                        OwnerAddress = SampleAddress.AddressList[3], ContractAddress = SampleAddress.AddressList[4]
                    }.ToByteArray();
                return null;
            });
            bridge.SetupGet(c => c.StateProvider).Returns(state.Object);
            bridge.Setup(c => c.CheckContractVersion(It.IsAny<string>(), It.IsAny<SmartContractRegistration>()))
                .Returns<string, SmartContractRegistration>((previous, registration) =>
                {
                    VersionChecks++;
                    CheckedPreviousVersion = previous;
                    CheckedCode = registration.Code;
                    var result = versions.CheckContractVersionAsync(previous, registration).GetAwaiter().GetResult();
                    VersionAccepted = result.IsSubsequentVersion;
                    return result;
                });
            // Existing known Zero code is deliberately instantiated. Submitted metadata-only bytes
            // never reach this constructor, the runner, or any executable-code load API.
            var zero = new Executive(typeof(BasicContractZero).Assembly);
            zero.SetHostSmartContractBridgeContext(bridge.Object);
            Executives.Setup(s => s.GetExecutiveAsync(It.IsAny<IChainContext>(), ZeroAddress)).ReturnsAsync(zero);
            Executives.Setup(s => s.PutExecutiveAsync(It.IsAny<IChainContext>(), ZeroAddress, zero)).Returns(Task.CompletedTask);
            var threshold = new Mock<IExecutionObserverThresholdProvider>();
            threshold.Setup(p => p.GetExecutionObserverThreshold(It.IsAny<IBlockIndex>()))
                .Returns(new AElf.Kernel.SmartContract.ExecutionObserverThreshold
                {
                    ExecutionBranchThreshold = SmartContractConstants.ExecutionBranchThreshold,
                    ExecutionCallThreshold = SmartContractConstants.ExecutionCallThreshold
                });
            var contexts = new TransactionContextFactory(threshold.Object);
            var synthetic = new SyntheticTransactionExecutionProvider();
            var readOnly = new TransactionReadOnlyExecutionService(Executives.Object, contexts, synthetic)
            {
                Logger = new CaptureLogger<TransactionReadOnlyExecutionService>(Logs, scopes)
            };
            // The estimator's real plain executor runs its pre-plugin stage. This controlled plugin
            // emits no fee transaction, so an unrelated balance failure cannot hide the version check.
            var prePlugin = new Mock<IPreExecutionPlugin>();
            prePlugin.Setup(p => p.GetPreTransactionsAsync(It.IsAny<IReadOnlyList<ContractServiceDescriptor>>(),
                    It.IsAny<ITransactionContext>()))
                .Returns<IReadOnlyList<ContractServiceDescriptor>, ITransactionContext>((_, _) =>
                {
                    PrePluginCalls++;
                    return Task.FromResult<IEnumerable<Transaction>>(Array.Empty<Transaction>());
                });
            var plain = new PlainTransactionExecutingService(Executives.Object, Array.Empty<IPostExecutionPlugin>(),
                new[] { prePlugin.Object }, contexts, new DefaultFeatureDisableService(), synthetic)
            {
                Logger = new CaptureLogger<PlainTransactionExecutingService>(Logs, scopes)
            };
            var chain = new Mock<IBlockchainService>();
            chain.Setup(s => s.GetChainId()).Returns(123);
            chain.Setup(s => s.GetChainAsync()).ReturnsAsync(new AElf.Kernel.Chain
            {
                Id = 123, BestChainHeight = 10, BestChainHash = HashHelper.ComputeFrom("fixture-block")
            });
            var options = new Mock<IOptionsMonitor<WebAppOptions>>();
            options.SetupGet(o => o.CurrentValue).Returns(new WebAppOptions { IsDebugMode = true });
            var multi = new Mock<IOptionsSnapshot<MultiTransactionOptions>>();
            multi.SetupGet(o => o.Value).Returns(new MultiTransactionOptions());
            _service = new TransactionAppService(readOnly, chain.Object,
                Mock.Of<IObjectMapper<ChainApplicationWebAppAElfModule>>(),
                Mock.Of<ITransactionResultStatusCacheProvider>(), plain, options.Object, multi.Object)
            {
                Logger = new CaptureLogger<TransactionAppService>(Logs, scopes)
            };
        }

        public Transaction CreateTransaction(string method, byte[] code)
        {
            var parameters = method == "ProposeUpdateContract"
                ? new ContractUpdateInput { Address = _target, Code = ByteString.CopyFrom(code) }.ToByteString()
                : new UserContractUpdateInput { Address = _target, Code = ByteString.CopyFrom(code) }.ToByteString();
            var tx = new Transaction
            {
                From = Address.FromPublicKey(_key.PublicKey), To = ZeroAddress, MethodName = method,
                Params = parameters, RefBlockNumber = 10, RefBlockPrefix = ByteString.CopyFrom(new byte[4])
            };
            tx.Signature = ByteString.CopyFrom(CryptoHelper.SignWithPrivateKey(_key.PrivateKey, tx.GetHash().ToByteArray()));
            return tx;
        }

        public async Task<bool> Invoke(string endpoint, Transaction transaction)
        {
            try
            {
                var raw = transaction.ToByteArray().ToHex();
                switch (endpoint)
                {
                    case "executeTransaction":
                        await _service.ExecuteTransactionAsync(new ExecuteTransactionDto { RawTransaction = raw });
                        return true;
                    case "executeRawTransaction":
                        await _service.ExecuteRawTransactionAsync(new ExecuteRawTransactionDto
                        {
                            RawTransaction = raw, Signature = transaction.Signature.ToByteArray().ToHex()
                        });
                        return true;
                    default:
                        var result = await _service.CalculateTransactionFeeAsync(new CalculateTransactionFeeInput { RawTransaction = raw });
                        LastError = result.Error;
                        return result.Success;
                }
            }
            catch (UserFriendlyException exception)
            {
                LastError = exception.Details;
                return false;
            }
        }
    }

    private static byte[] AssemblyBytes(Version version)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("UnloadedUpgrade.dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddAssembly(metadata.GetOrAddString("UnloadedUpgrade"), version, default, default,
            (AssemblyFlags)0, AssemblyHashAlgorithm.None);
        var builder = new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics:
                Characteristics.ExecutableImage | Characteristics.Dll), new MetadataRootBuilder(metadata), new BlobBuilder());
        var image = new BlobBuilder();
        builder.Serialize(image);
        return image.ToArray();
    }

    private sealed class LogEntry
    {
        public LogLevel Level { get; init; }
        public Dictionary<string, object> Fields { get; init; }
    }

    private sealed class CaptureLogger<T> : ILogger<T>
    {
        private readonly List<LogEntry> _entries;
        private readonly LoggerExternalScopeProvider _scopes;
        public CaptureLogger(List<LogEntry> entries, LoggerExternalScopeProvider scopes)
        {
            _entries = entries;
            _scopes = scopes;
        }
        public IDisposable BeginScope<TState>(TState state) => _scopes.Push(state);
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception,
            Func<TState, Exception, string> formatter)
        {
            var fields = new Dictionary<string, object>();
            _scopes.ForEachScope((scope, values) => AddFields(scope, values), fields);
            AddFields(state, fields);
            lock (_entries)
                _entries.Add(new LogEntry { Level = logLevel, Fields = fields });
        }
        private static void AddFields(object state, Dictionary<string, object> fields)
        {
            if (state is IEnumerable<KeyValuePair<string, object>> values)
                foreach (var pair in values)
                    fields[pair.Key] = pair.Value;
        }
    }
}
