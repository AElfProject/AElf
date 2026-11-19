using System;
using System.Threading.Tasks;
using AElf.Kernel;
using AElf.Kernel.Blockchain.Application;
using AElf.Kernel.SmartContract.Application;
using AElf.Types;
using AElf.WebApp.Application.Chain.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Volo.Abp;
using Volo.Abp.Application.Services;

namespace AElf.WebApp.Application.Chain;

public interface IContractFileDescriptorSetAppService
{
    Task<byte[]> GetContractFileDescriptorSetAsync(string address);
}

public class ContractFileDescriptorSetAppService : ApplicationService, IContractFileDescriptorSetAppService
{
    private readonly IBlockchainService _blockchainService;
    private readonly ITransactionReadOnlyExecutionService _transactionReadOnlyExecutionService;

    public ContractFileDescriptorSetAppService(IBlockchainService blockchainService,
        ITransactionReadOnlyExecutionService transactionReadOnlyExecutionService)
    {
        _blockchainService = blockchainService;
        _transactionReadOnlyExecutionService = transactionReadOnlyExecutionService;
        Logger = NullLogger<ContractFileDescriptorSetAppService>.Instance;
    }

    public ILogger<ContractFileDescriptorSetAppService> Logger { get; set; }

    /// <summary>
    ///     Get the protobuf definitions related to a contract
    /// </summary>
    /// <param name="address">contract address</param>
    /// <returns></returns>
    public async Task<byte[]> GetContractFileDescriptorSetAsync(string address)
    {
        using var scope = new RpcRequestLogScope(Logger, "contractFileDescriptorSet", _blockchainService.GetChainId());
        Address contractAddress = null;
        try
        {
            contractAddress = Address.FromBase58(address);
            var result = await GetFileDescriptorSetAsync(contractAddress);
            Logger.LogInformation(
                "ContractQueryHandled QueryMethod={QueryMethod} Result={Result} ContractAddress={ContractAddress} TargetMethodInvoked={TargetMethodInvoked}",
                "executive_path", "descriptor_returned", contractAddress.ToBase58(), false);
            return result;
        }
        catch (Exception e)
        {
            Logger.LogError(
                "ContractQueryHandled QueryMethod={QueryMethod} Result={Result} ContractAddress={ContractAddress} ErrorType={ErrorType}",
                contractAddress == null ? "address_decoding" : "executive_path", "failed",
                contractAddress?.ToBase58(), e.GetType().Name);
            throw new UserFriendlyException(Error.Message[Error.NotFound], Error.NotFound.ToString());
        }
    }

    private async Task<byte[]> GetFileDescriptorSetAsync(Address address)
    {
        var chain = await _blockchainService.GetChainAsync();
        var chainContext = new ChainContext
        {
            BlockHash = chain.BestChainHash,
            BlockHeight = chain.BestChainHeight
        };

        return await _transactionReadOnlyExecutionService.GetFileDescriptorSetAsync(chainContext, address);
    }
}