using System;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Reflection.Metadata;
using System.Threading.Tasks;
using AElf.Kernel.SmartContract.Infrastructure;
using AElf.Types;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Volo.Abp.DependencyInjection;

namespace AElf.Kernel.SmartContract.Application;

public class SmartContractService : ISmartContractService, ITransientDependency
{
    private readonly ISmartContractRunnerContainer _smartContractRunnerContainer;

    public SmartContractService(
        ISmartContractRunnerContainer smartContractRunnerContainer)
    {
        _smartContractRunnerContainer = smartContractRunnerContainer;
        Logger = NullLogger<SmartContractService>.Instance;
    }

    public ILogger<SmartContractService> Logger { get; set; }

    /// <inheritdoc />
    public Task DeployContractAsync(ContractDto contractDto)
    {
        CheckRunner(contractDto.SmartContractRegistration.Category);
        return Task.CompletedTask;
    }

    public Task UpdateContractAsync(ContractDto contractDto)
    {
        return Task.CompletedTask;
    }
    
    public async Task<ContractInfoDto> DeployContractAsync(SmartContractRegistration registration)
    {
        var contractVersion = await GetVersion(registration);
        return new ContractInfoDto
        {
            ContractVersion = contractVersion
        };
    }

    public async Task<ContractInfoDto> UpdateContractAsync(string previousContractVersion,SmartContractRegistration registration)
    {
        var newContractVersion = await GetVersion(registration);
        var isSubsequentVersion = CheckVersion(previousContractVersion,newContractVersion);
        return new ContractInfoDto
        {
            ContractVersion = newContractVersion,
            IsSubsequentVersion = isSubsequentVersion
        };
    }

    public async Task<ContractVersionCheckDto> CheckContractVersionAsync(string previousContractVersion,SmartContractRegistration registration)
    {
        var newContractVersion = await GetVersion(registration);
        var isSubsequentVersion = CheckVersion(previousContractVersion,newContractVersion);
        return new ContractVersionCheckDto
        {
            IsSubsequentVersion = isSubsequentVersion
        };
    }

    private void CheckRunner(int category)
    {
        _smartContractRunnerContainer.GetRunner(category);
    }

    private Task<string> GetVersion(SmartContractRegistration registration)
    {
        var codeHash = HashHelper.ComputeFrom(registration.Code.ToByteArray()).ToHex();
        try
        {
            // Preserve category validation, but never run submitted code to read its version.
            CheckRunner(registration.Category);
            using var stream = new MemoryStream(registration.Code.ToByteArray(), writable: false);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata)
                throw new BadImageFormatException("Contract code has no managed metadata.");
            var metadata = pe.GetMetadataReader();
            if (!metadata.IsAssembly)
                throw new BadImageFormatException("Contract code is not an assembly.");
            var version = metadata.GetAssemblyDefinition().Version.ToString();
            Logger.LogInformation(
                "ContractVersionRead: read assembly version from static metadata. Category={Category} CodeHash={CodeHash} ContractVersion={ContractVersion}",
                registration.Category, codeHash, version);
            return Task.FromResult(version);
        }
        catch (Exception exception)
        {
            // Bad-image diagnostics originate in submitted PE/metadata; unexpected node faults retain full diagnostics.
            if (exception is BadImageFormatException)
                Logger.LogError(
                    "ContractVersionRead: failed to read static metadata. Category={Category} CodeHash={CodeHash} ExceptionType={ExceptionType}",
                    registration.Category, codeHash, exception.GetType().FullName);
            else
                Logger.LogError(exception,
                    "ContractVersionRead: failed to read assembly version. Category={Category} CodeHash={CodeHash}",
                    registration.Category, codeHash);
            throw;
        }
    }

    private bool CheckVersion(string previousContractVersion,string newContractVersion)
    {
        if (newContractVersion.IsNullOrEmpty())
        {
            return false;
        }

        if (previousContractVersion.IsNullOrEmpty())
        {
            return true;
        }

        return  new Version(previousContractVersion) < new Version(newContractVersion);
    }
}