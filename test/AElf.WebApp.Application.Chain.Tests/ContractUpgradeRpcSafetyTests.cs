using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Threading.Tasks;
using AElf.Kernel;
using AElf.Kernel.Account.Application;
using AElf.Kernel.SmartContract.Application;
using AElf.Kernel.SmartContract.Domain;
using AElf.Kernel.SmartContract.Infrastructure;
using AElf.Types;
using AElf.WebApp.Application.Chain.Dto;
using Google.Protobuf;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Volo.Abp;
using Xunit;
using Xunit.Abstractions;

namespace AElf.WebApp.Application.Chain.Tests;

[Collection(nameof(ContractQueryAppServiceSafetyCollection))]
public class ContractUpgradeRpcSafetyTests : RpcSafetyTestBase
{
    private const int ProbeCategory = 9123;
    public ContractUpgradeRpcSafetyTests(ITestOutputHelper output) : base(output) { }

    protected override IHostBuilder CreateHostBuilder() => base.CreateHostBuilder().ConfigureLogging(builder =>
        builder.AddFilter(typeof(SmartContractService).FullName, LogLevel.Information));

    [Theory]
    [InlineData("executeTransaction", "ProposeUpdateContract")]
    [InlineData("executeRawTransaction", "ProposeUpdateContract")]
    [InlineData("calculateTransactionFee", "ProposeUpdateContract")]
    [InlineData("executeTransaction", "UpdateUserSmartContract")]
    [InlineData("executeRawTransaction", "UpdateUserSmartContract")]
    [InlineData("calculateTransactionFee", "UpdateUserSmartContract")]
    public async Task Upgrade_Rpcs_Reach_Real_Version_Check_Without_Running_Submitted_Code(string endpoint, string method)
    {
        // This runner is only a fail-closed boundary for submitted metadata. Existing Zero,
        // token/fee contracts, bridge, state services and RPC/execution services remain real.
        var runner = new Mock<ISmartContractRunner>(MockBehavior.Strict);
        runner.SetupGet(r => r.Category).Returns(ProbeCategory);
        runner.Setup(r => r.RunAsync(It.IsAny<SmartContractRegistration>()))
            .Throws(new InvalidOperationException("Submitted metadata must never be executed."));
        GetRequiredService<ISmartContractRunnerContainer>().AddRunner(ProbeCategory, runner.Object);
        var logs = new VersionReadLogProvider();
        GetRequiredService<ILoggerFactory>().AddProvider(logs);
        foreach (var version in new[] { new Version(2, 0, 0, 0), new Version(1, 0, 0, 0), new Version(0, 9, 0, 0) })
        {
            var context = await Helper.GetChainContextAsync();
            var target = Address.FromPublicKey(AElf.Cryptography.CryptoHelper.GenerateKeyPair().PublicKey);
            var author = await GetRequiredService<IAccountService>().GetAccountAsync();
            var state = await GetRequiredService<IBlockStateSetManger>().GetBlockStateSetAsync(context.BlockHash);
            var path = new ScopedStatePath { Address = Zero, Path = new StatePath { Parts = { "ContractInfos", target.ToString() } } };
            state.Changes[path.ToStateKey()] = new AElf.Standards.ACS0.ContractInfo
            {
                Author = author, Deployer = author, Category = ProbeCategory, ContractVersion = "1.0.0.0",
                CodeHash = HashHelper.ComputeFrom("existing-benign-contract"), SerialNumber = 1
            }.ToByteString();
            await GetRequiredService<IBlockStateSetManger>().SetBlockStateSetAsync(state);
            var code = AssemblyBytes(version);
            var parameters = method == "ProposeUpdateContract"
                ? new AElf.Standards.ACS0.ContractUpdateInput { Address = target, Code = ByteString.CopyFrom(code) }.ToByteString()
                : new AElf.Standards.ACS0.UserContractUpdateInput { Address = target, Code = ByteString.CopyFrom(code) }.ToByteString();
            var tx = await SignedAsync(Zero, method, parameters);
            string error = null;
            var accepted = true;
            try
            {
                if (endpoint == "executeTransaction") await Service.ExecuteTransactionAsync(new ExecuteTransactionDto { RawTransaction = tx.ToByteArray().ToHex() });
                else if (endpoint == "executeRawTransaction") await Service.ExecuteRawTransactionAsync(new ExecuteRawTransactionDto
                    { RawTransaction = tx.ToByteArray().ToHex(), Signature = tx.Signature.ToByteArray().ToHex() });
                else
                {
                    var result = await Service.CalculateTransactionFeeAsync(new CalculateTransactionFeeInput { RawTransaction = tx.ToByteArray().ToHex() });
                    accepted = result.Success;
                    error = result.Error;
                }
            }
            catch (UserFriendlyException exception) { accepted = false; error = exception.Details; }

            var reads = logs.Reads.Where(r => Equals(r["CodeHash"], HashHelper.ComputeFrom(code).ToHex())).ToList();
            // No permission, balance, registration or fee failure before this read can pass.
            reads.Count.ShouldBe(1);
            reads.Single()["ContractVersion"].ShouldBe(version.ToString());
            runner.Verify(r => r.RunAsync(It.IsAny<SmartContractRegistration>()), Times.Never);
            if (version <= new Version(1, 0, 0, 0))
            {
                accepted.ShouldBeFalse();
                error.ShouldContain("lower than the effective version");
            }
            else if (error != null) error.ShouldNotContain("lower than the effective version");
            // Successful metadata checks may later hit the real governance/inline path in fee
            // simulation. Such a later error is not counted as proof of reaching this read.
        }
    }

    // Metadata-only PE: no contract class, constructor, service binding or executable method.
    private static byte[] AssemblyBytes(Version version)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("UnloadedUpgrade.dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddAssembly(metadata.GetOrAddString("UnloadedUpgrade"), version, default, default, (AssemblyFlags)0, AssemblyHashAlgorithm.None);
        var builder = new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.ExecutableImage | Characteristics.Dll),
            new MetadataRootBuilder(metadata), new BlobBuilder());
        var image = new BlobBuilder();
        builder.Serialize(image);
        return image.ToArray();
    }

    // Observe existing container-created SmartContractService instances without replacing them.
    private sealed class VersionReadLogProvider : ILoggerProvider, ILogger
    {
        public List<Dictionary<string, object>> Reads { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable BeginScope<TState>(TState state) => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            if (state is not IEnumerable<KeyValuePair<string, object>> fields) return;
            var values = fields.ToDictionary(p => p.Key, p => p.Value);
            if (logLevel == LogLevel.Information && values.TryGetValue("{OriginalFormat}", out var format) && format.ToString().StartsWith("ContractVersionRead:"))
                lock (Reads) Reads.Add(values);
        }
    }
}
