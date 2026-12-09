using System;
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
using Moq;
using Org.BouncyCastle.Security;
using Shouldly;
using Xunit;

namespace AElf.Kernel.SmartContract.Application;

public class SmartContractVersionMetadataTests : SmartContractTestBase
{
    private const int ProbeCategory = 9123;
    private readonly SmartContractService _service;

    public SmartContractVersionMetadataTests()
    {
        _service = GetRequiredService<SmartContractService>();
    }

    [Theory]
    [InlineData("deploy")]
    [InlineData("update")]
    [InlineData("check")]
    public async Task All_Version_Readers_Must_Not_Run_Submitted_Code(string caller)
    {
        var runner = CreateRunnerProbe();
        GetRequiredService<ISmartContractRunnerContainer>().AddRunner(ProbeCategory, runner.Object);
        var service = _service;
        var registration = Registration(AssemblyBytes(new Version(2, 3, 4, 5)));
        registration.Category = ProbeCategory;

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
        var service = _service;
        var registration = Registration(AssemblyBytes(new Version(2, 3, 4, 5)));
        (await service.CheckContractVersionAsync(previous, registration)).IsSubsequentVersion.ShouldBe(expected);
        (await service.UpdateContractAsync(previous, registration)).IsSubsequentVersion.ShouldBe(expected);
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
        var service = _service;
        await Should.ThrowAsync<BadImageFormatException>(() => service.DeployContractAsync(Registration(bytes)));
    }

    [Fact]
    public async Task Unknown_Category_Still_Fails_Before_Reading_Version()
    {
        var service = _service;
        var registration = Registration(AssemblyBytes(new Version(1, 0, 0, 0)));
        registration.Category = 9876;
        registration.Code = ByteString.Empty; // Category validation must precede invalid PE parsing.
        await Should.ThrowAsync<InvalidParameterException>(() => service.CheckContractVersionAsync("", registration));
    }

    [Fact]
    public async Task Version_Uses_Assembly_Definition()
    {
        var service = _service;
        var bytes = File.ReadAllBytes(typeof(SmartContractVersionMetadataTests).Assembly.Location);
        var registration = Registration(bytes);
        registration.CodeHash = Hash.Empty; // Submitted hashes are not evidence of the bytes read.
        (await service.DeployContractAsync(registration)).ContractVersion.ShouldBe(
            typeof(SmartContractVersionMetadataTests).Assembly.GetName().Version.ToString());
    }

    private static Mock<ISmartContractRunner> CreateRunnerProbe()
    {
        var runner = new Mock<ISmartContractRunner>();
        runner.SetupGet(r => r.Category).Returns(ProbeCategory);
        runner.Setup(r => r.RunAsync(It.IsAny<SmartContractRegistration>()))
            .Throws(new InvalidOperationException("RUNNER_PROBE: submitted code would be instantiated and bound."));
        return runner;
    }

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
