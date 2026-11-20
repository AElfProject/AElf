using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Threading.Tasks;
using AElf.Kernel.SmartContract.Infrastructure;
using AElf.Types;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Moq;
using Org.BouncyCastle.Security;
using Shouldly;
using Xunit;

namespace AElf.Kernel.SmartContract.Application;

public class SmartContractVersionMetadataTests
{
    [Theory]
    [InlineData("deploy")]
    [InlineData("update")]
    [InlineData("check")]
    public async Task All_Version_Readers_Must_Not_Run_Submitted_Code(string caller)
    {
        var runner = CreateRunnerProbe();
        var service = CreateService(runner);
        var registration = Registration(AssemblyBytes(new Version(2, 3, 4, 5)));

        switch (caller)
        {
            case "deploy":
                (await service.DeployContractAsync(registration)).ContractVersion.ShouldBe("2.3.4.5");
                break;
            case "update":
                var info = await service.UpdateContractAsync("1.0.0.0", registration);
                info.ContractVersion.ShouldBe("2.3.4.5");
                info.IsSubsequentVersion.ShouldBeTrue();
                break;
            default:
                (await service.CheckContractVersionAsync("1.0.0.0", registration)).IsSubsequentVersion.ShouldBeTrue();
                break;
        }

        runner.Verify(r => r.RunAsync(It.IsAny<SmartContractRegistration>()), Times.Never);
    }

    [Theory]
    [InlineData("1.0.0.0", true)]
    [InlineData("2.3.4.5", false)]
    [InlineData("3.0.0.0", false)]
    [InlineData("", true)]
    [InlineData(null, true)]
    public async Task Assembly_Version_Comparison_Is_Preserved(string previous, bool expected)
    {
        var runner = CreateRunnerProbe();
        var service = CreateService(runner);
        var registration = Registration(AssemblyBytes(new Version(2, 3, 4, 5)));
        (await service.CheckContractVersionAsync(previous, registration)).IsSubsequentVersion.ShouldBe(expected);
        (await service.UpdateContractAsync(previous, registration)).IsSubsequentVersion.ShouldBe(expected);
        runner.Verify(r => r.RunAsync(It.IsAny<SmartContractRegistration>()), Times.Never);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("garbage")]
    [InlineData("truncated")]
    [InlineData("native")]
    [InlineData("module")]
    public async Task Invalid_Images_Fail_Without_Executable_Fallback(string kind)
    {
        var bytes = kind switch
        {
            "empty" => Array.Empty<byte>(),
            "garbage" => new byte[] { 1, 2, 3, 4 },
            "truncated" => AssemblyBytes(new Version(1, 0, 0, 0)).Take(150).ToArray(),
            "module" => AssemblyBytes(new Version(1, 0, 0, 0), false),
            _ => NativeImage()
        };
        var runner = CreateRunnerProbe();
        var service = CreateService(runner);
        var logger = new Mock<ILogger<SmartContractService>>();
        service.Logger = logger.Object;
        await Should.ThrowAsync<BadImageFormatException>(() => service.DeployContractAsync(Registration(bytes)));
        logger.Invocations.ShouldContain(i => i.Method.Name == nameof(ILogger.Log) &&
            (LogLevel)i.Arguments[0] == LogLevel.Error &&
            i.Arguments[2].ToString().Contains("failed to read") &&
            i.Arguments[2].ToString().Contains(HashHelper.ComputeFrom(bytes).ToHex()) &&
            i.Arguments[3] == null);
        runner.Verify(r => r.RunAsync(It.IsAny<SmartContractRegistration>()), Times.Never);
    }

    [Fact]
    public async Task Unknown_Category_Still_Fails_Before_Reading_Version()
    {
        var runner = CreateRunnerProbe();
        var service = CreateService(runner);
        var registration = Registration(AssemblyBytes(new Version(1, 0, 0, 0)));
        registration.Category = 9876;
        await Should.ThrowAsync<InvalidParameterException>(() => service.CheckContractVersionAsync("", registration));
        runner.Verify(r => r.RunAsync(It.IsAny<SmartContractRegistration>()), Times.Never);
    }

    [Fact]
    public async Task Internal_Runner_Container_Failure_Retains_Full_Diagnostics()
    {
        var failure = new InvalidOperationException("runner configuration failure", new IOException("configuration read failure"));
        var runners = new Mock<ISmartContractRunnerContainer>();
        runners.Setup(r => r.GetRunner(It.IsAny<int>())).Throws(failure);
        var logger = new Mock<ILogger<SmartContractService>>();
        var service = new SmartContractService(runners.Object) { Logger = logger.Object };
        var exception = await Should.ThrowAsync<InvalidOperationException>(() => service.DeployContractAsync(
            Registration(AssemblyBytes(new Version(1, 0, 0, 0)))));
        exception.ShouldBeSameAs(failure);
        logger.Invocations.ShouldContain(i => i.Method.Name == nameof(ILogger.Log) &&
            (LogLevel)i.Arguments[0] == LogLevel.Error && ReferenceEquals(i.Arguments[3], failure));
    }

    [Fact]
    public async Task Version_Uses_Assembly_Definition_And_Logs_Actual_Code_Hash()
    {
        var service = CreateService(CreateRunnerProbe());
        var logger = new Mock<ILogger<SmartContractService>>();
        service.Logger = logger.Object;
        var bytes = File.ReadAllBytes(typeof(SmartContractVersionMetadataTests).Assembly.Location);
        var registration = Registration(bytes);
        registration.CodeHash = Hash.Empty; // Submitted hashes are not evidence of the bytes read.
        (await service.DeployContractAsync(registration)).ContractVersion.ShouldBe(
            typeof(SmartContractVersionMetadataTests).Assembly.GetName().Version.ToString());
        logger.Invocations.ShouldContain(i => i.Method.Name == nameof(ILogger.Log) &&
            i.Arguments[2].ToString().Contains("ContractVersionRead") &&
            i.Arguments[2].ToString().Contains(HashHelper.ComputeFrom(bytes).ToHex()) &&
            i.Arguments[2].ToString().Contains("static metadata"));
    }

    private static Mock<ISmartContractRunner> CreateRunnerProbe()
    {
        var runner = new Mock<ISmartContractRunner>();
        runner.SetupGet(r => r.Category).Returns(KernelConstants.DefaultRunnerCategory);
        runner.Setup(r => r.RunAsync(It.IsAny<SmartContractRegistration>()))
            .Throws(new InvalidOperationException("RUNNER_PROBE: submitted code would be instantiated and bound."));
        return runner;
    }

    private static SmartContractService CreateService(Mock<ISmartContractRunner> runner) =>
        new(new SmartContractRunnerContainer(new[] { runner.Object }));

    private static SmartContractRegistration Registration(byte[] bytes) => new()
    {
        Category = KernelConstants.DefaultRunnerCategory,
        Code = ByteString.CopyFrom(bytes),
        CodeHash = HashHelper.ComputeFrom(bytes)
    };

    // A managed PE with metadata only: no contract, constructor, service binding or runtime dependencies.
    private static byte[] AssemblyBytes(Version version, bool assembly = true)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("VersionProbe.dll"),
            metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        if (assembly)
            metadata.AddAssembly(metadata.GetOrAddString("VersionProbe"), version, default, default,
                (AssemblyFlags)0, AssemblyHashAlgorithm.None);
        var builder = new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics:
                Characteristics.ExecutableImage | Characteristics.Dll),
            new MetadataRootBuilder(metadata), new BlobBuilder());
        var image = new BlobBuilder();
        builder.Serialize(image);
        return image.ToArray();
    }

    private static byte[] NativeImage()
    {
        var bytes = AssemblyBytes(new Version(1, 0, 0, 0));
        using var pe = new PEReader(new MemoryStream(bytes));
        // Remove the CLR data-directory entry without introducing executable code.
        var directoryOffset = pe.PEHeaders.PEHeader.Magic == PEMagic.PE32 ? 96 : 112;
        var entry = pe.PEHeaders.PEHeaderStartOffset + directoryOffset + 14 * 8;
        Array.Clear(bytes, entry, 8);
        return bytes;
    }
}
