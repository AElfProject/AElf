using System;
using System.Threading.Tasks;
using AElf.Kernel;
using AElf.Kernel.Blockchain.Application;
using AElf.Kernel.SmartContract.Application;
using AElf.Types;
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
        Address contractAddress = null;
        try
        {
            contractAddress = Address.FromBase58(address);
            var result = await GetFileDescriptorSetAsync(contractAddress);
            Logger.LogInformation(
                "ContractQueryHandled: returned file descriptor set through executive. ContractAddress={ContractAddress}",
                contractAddress.ToBase58());
            return result;
        }
        catch (Exception e)
        {
            // Invalid address decoding is the only boundary here that consumes the raw request string.
            if (contractAddress == null && e is (FormatException or ArgumentException))
                Logger.LogError("ContractQueryHandled: invalid descriptor query address. ExceptionType={ExceptionType}", e.GetType().FullName);
            else
                Logger.LogError(e, "ContractQueryHandled: failed to read file descriptor set through executive. ContractAddress={ContractAddress}",
                    contractAddress?.ToBase58());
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