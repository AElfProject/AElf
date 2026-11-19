using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AElf.Kernel.SmartContract.Infrastructure;
using AElf.Types;
using Google.Protobuf.Reflection;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AElf.Kernel.SmartContract.Application;

public class TransactionReadOnlyExecutionService : ITransactionReadOnlyExecutionService
{
    private readonly ISmartContractExecutiveService _smartContractExecutiveService;
    private readonly ISyntheticTransactionExecutionProvider _syntheticTransactionExecutionProvider;
    private readonly ITransactionContextFactory _transactionContextFactory;

    public TransactionReadOnlyExecutionService(ISmartContractExecutiveService smartContractExecutiveService,
        ITransactionContextFactory transactionContextFactory,
        ISyntheticTransactionExecutionProvider syntheticTransactionExecutionProvider)
    {
        _smartContractExecutiveService = smartContractExecutiveService;
        _transactionContextFactory = transactionContextFactory;
        _syntheticTransactionExecutionProvider = syntheticTransactionExecutionProvider;
        Logger = NullLogger<TransactionReadOnlyExecutionService>.Instance;
    }

    public ILogger<TransactionReadOnlyExecutionService> Logger { get; set; }

    public async Task<TransactionTrace> ExecuteAsync(IChainContext chainContext, Transaction transaction,
        Timestamp currentBlockTime)
    {
        var transactionContext = _transactionContextFactory.Create(transaction, chainContext, currentBlockTime);
        using var executionScope = Logger.BeginScope(new Dictionary<string, object>
        {
            ["TransactionId"] = transaction.GetHash().ToHex(),
            ["ContractAddress"] = transaction.To?.Value.Length == AElfConstants.AddressHashLength
                ? transaction.To.ToBase58() : null,
            ["Method"] = BoundedMethodName(transaction.MethodName),
            ["ExecutionSource"] = "read_only_execution",
            ["ExecutionBlockHeight"] = transactionContext.BlockHeight,
            ["PreviousBlockHash"] = chainContext.BlockHash?.ToHex()
        });
        if (_syntheticTransactionExecutionProvider.TryApply(transaction, transactionContext.Trace))
        {
            Logger.LogInformation(
                "ContractExecutionSkipped Reason={Reason} Phase={Phase} Result={Result} " +
                "TransactionId={TransactionId} ContractAddress={ContractAddress} Method={Method} " +
                "ExecutiveAcquired={ExecutiveAcquired} Depth={Depth} OriginTransactionId={OriginTransactionId} " +
                "BlockHeight={BlockHeight} PreviousBlockHash={PreviousBlockHash}",
                "blocked_contract_address", "read_only_execution", "synthetic_success",
                transactionContext.Trace.TransactionId.ToHex(), transaction.To.ToBase58(),
                BoundedMethodName(transaction.MethodName), false, transactionContext.CallDepth,
                transactionContext.OriginTransactionId?.ToHex(), transactionContext.BlockHeight,
                chainContext.BlockHash?.ToHex());
            return transactionContext.Trace;
        }
        var executive = await _smartContractExecutiveService.GetExecutiveAsync(
            chainContext, transaction.To);

        try
        {
            await executive.ApplyAsync(transactionContext);
        }
        finally
        {
            await _smartContractExecutiveService.PutExecutiveAsync(chainContext, transaction.To, executive);
        }

        return transactionContext.Trace;
    }

    private static string BoundedMethodName(string method)
    {
        if (method == null) return null;
        var bounded = method.Length > 128 ? method.Substring(0, 128) : method;
        return bounded.Replace('\r', ' ').Replace('\n', ' ');
    }

    public Task<byte[]> GetFileDescriptorSetAsync(IChainContext chainContext, Address address)
    {
        return QueryExecutiveAsync(chainContext, address, "file_descriptor_set", e => e.GetFileDescriptorSet());
    }

    public async Task<IEnumerable<FileDescriptor>> GetFileDescriptorsAsync(IChainContext chainContext, Address address)
    {
        return await QueryExecutiveAsync(chainContext, address, "file_descriptors",
            e => e.GetFileDescriptors().ToArray());
    }

    private async Task<T> QueryExecutiveAsync<T>(IChainContext chainContext, Address address, string query,
        Func<IExecutive, T> read)
    {
        var contractAddress = address?.Value.Length == AElfConstants.AddressHashLength ? address.ToBase58() : null;
        IExecutive executive = null;
        T output;
        try
        {
            try
            {
                executive = await _smartContractExecutiveService.GetExecutiveAsync(chainContext, address);
                output = read(executive);
            }
            finally
            {
                if (executive != null)
                    await _smartContractExecutiveService.PutExecutiveAsync(chainContext, address, executive);
            }
        }
        catch (Exception exception)
        {
            Logger.LogError(
                "ContractQueryHandled Query={Query} QueryMethod={QueryMethod} Result={Result} ExecutiveAcquired={ExecutiveAcquired} TargetMethodInvoked={TargetMethodInvoked} ContractAddress={ContractAddress} SnapshotBlockHeight={SnapshotBlockHeight} SnapshotBlockHash={SnapshotBlockHash} ErrorType={ErrorType}",
                query, "executive_path", "failed", executive != null, false, contractAddress,
                chainContext?.BlockHeight, chainContext?.BlockHash?.ToHex(), exception.GetType().Name);
            throw;
        }

        // Acquisition may initialize a new executive or reuse one. This path does not call ApplyAsync.
        Logger.LogInformation(
            "ContractQueryHandled Query={Query} QueryMethod={QueryMethod} Result={Result} ExecutiveAcquired={ExecutiveAcquired} TargetMethodInvoked={TargetMethodInvoked} ContractAddress={ContractAddress} SnapshotBlockHeight={SnapshotBlockHeight} SnapshotBlockHash={SnapshotBlockHash}",
            query, "executive_path", "returned", executive != null, false, contractAddress,
            chainContext?.BlockHeight, chainContext?.BlockHash?.ToHex());
        return output;
    }

    public async Task<string> GetTransactionParametersAsync(IChainContext chainContext, Transaction transaction)
    {
        var address = transaction.To;
        IExecutive executive = null;
        try
        {
            executive = await _smartContractExecutiveService.GetExecutiveAsync(chainContext, address);
            return executive.GetJsonStringOfParameters(transaction.MethodName, transaction.Params.ToByteArray());
        }
        finally
        {
            if (executive != null)
                await _smartContractExecutiveService.PutExecutiveAsync(chainContext, address, executive);
        }
    }

    public async Task<bool> IsViewTransactionAsync(IChainContext chainContext, Transaction transaction)
    {
        var address = transaction.To;
        IExecutive executive = null;
        try
        {
            executive = await _smartContractExecutiveService.GetExecutiveAsync(chainContext, address);
            return executive.IsView(transaction.MethodName);
        }
        finally
        {
            if (executive != null)
                await _smartContractExecutiveService.PutExecutiveAsync(chainContext, address, executive);
        }
    }
}
