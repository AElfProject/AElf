using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AElf.Cryptography;
using AElf.Kernel;
using AElf.Kernel.Blockchain.Application;
using AElf.Kernel.FeeCalculation.Extensions;
using AElf.Kernel.SmartContract.Application;
using AElf.Kernel.TransactionPool;
using AElf.Types;
using AElf.WebApp.Application.Chain.Dto;
using AElf.WebApp.Application.Chain.Infrastructure;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Volo.Abp;
using Volo.Abp.EventBus.Local;
using Volo.Abp.ObjectMapping;

namespace AElf.WebApp.Application.Chain;

public interface ITransactionAppService
{
    Task<string> ExecuteTransactionAsync(ExecuteTransactionDto input);

    Task<string> ExecuteRawTransactionAsync(ExecuteRawTransactionDto input);

    Task<CreateRawTransactionOutput> CreateRawTransactionAsync(CreateRawTransactionInput input);

    Task<SendRawTransactionOutput> SendRawTransactionAsync(SendRawTransactionInput input);

    Task<SendTransactionOutput> SendTransactionAsync(SendTransactionInput input);

    Task<SendMultiTransactionOutput> SendMultiTransactionAsync(SendMultiTransactionInput input);

    Task<string[]> SendTransactionsAsync(SendTransactionsInput input);

    Task<CalculateTransactionFeeOutput> CalculateTransactionFeeAsync(CalculateTransactionFeeInput input);
}

public class TransactionAppService : AElfAppService, ITransactionAppService
{
    private readonly IBlockchainService _blockchainService;
    private readonly IObjectMapper<ChainApplicationWebAppAElfModule> _objectMapper;
    private readonly ITransactionReadOnlyExecutionService _transactionReadOnlyExecutionService;
    private readonly ITransactionResultStatusCacheProvider _transactionResultStatusCacheProvider;
    private readonly IPlainTransactionExecutingService _plainTransactionExecutingService;
    private readonly WebAppOptions _webAppOptions;
    private readonly MultiTransactionOptions _multiTransactionOptions;

    public TransactionAppService(ITransactionReadOnlyExecutionService transactionReadOnlyExecutionService,
        IBlockchainService blockchainService, IObjectMapper<ChainApplicationWebAppAElfModule> objectMapper,
        ITransactionResultStatusCacheProvider transactionResultStatusCacheProvider,
        IPlainTransactionExecutingService plainTransactionExecutingService,
        IOptionsMonitor<WebAppOptions> webAppOptions,
        IOptionsSnapshot<MultiTransactionOptions> multiTransactionSignerOptions)
    {
        _transactionReadOnlyExecutionService = transactionReadOnlyExecutionService;
        _blockchainService = blockchainService;
        _objectMapper = objectMapper;
        _transactionResultStatusCacheProvider = transactionResultStatusCacheProvider;
        _plainTransactionExecutingService = plainTransactionExecutingService;
        _multiTransactionOptions = multiTransactionSignerOptions.Value;
        _webAppOptions = webAppOptions.CurrentValue;

        LocalEventBus = NullLocalEventBus.Instance;
        Logger = NullLogger<TransactionAppService>.Instance;
    }

    public ILocalEventBus LocalEventBus { get; set; }

    public ILogger<TransactionAppService> Logger { get; set; }

    /// <summary>
    ///     Call a read-only method on a contract.
    /// </summary>
    /// <returns></returns>
    public async Task<string> ExecuteTransactionAsync(ExecuteTransactionDto input)
    {
        using var request = new RpcRequestLogScope(Logger, "executeTransaction", _blockchainService.GetChainId());
        Transaction transaction;

        try
        {
            var byteArray = ByteArrayHelper.HexStringToByteArray(input.RawTransaction);
            transaction = Transaction.Parser.ParseFrom(byteArray);
        }
        catch (Exception e)
        {
            Logger.LogError("RpcRequestParsingFailed Phase={Phase} ExceptionType={ExceptionType}",
                "transaction_decoding", e.GetType().FullName);
            throw new UserFriendlyException(Error.Message[Error.InvalidParams],
                Error.InvalidParams.ToString());
        }

        if (!transaction.VerifySignature())
            throw new UserFriendlyException(Error.Message[Error.InvalidSignature],
                Error.InvalidSignature.ToString());

        using var transactionScope = RpcRequestLogScope.ForTransaction(Logger, transaction);
        RejectBlockedTransactions(new[] { transaction }, "executeTransaction", "before_read_only_execution", requestId: request.RequestId);

        try
        {
            var response = await CallReadOnlyAsync(transaction);
            return response?.ToHex();
        }
        catch (Exception e)
        {
            using var detail = new StringReader(e.Message);
            throw new UserFriendlyException(Error.Message[Error.InvalidTransaction],
                Error.InvalidTransaction.ToString(), await detail.ReadLineAsync());
        }
    }

    public async Task<string> ExecuteRawTransactionAsync(ExecuteRawTransactionDto input)
    {
        using var request = new RpcRequestLogScope(Logger, "executeRawTransaction", _blockchainService.GetChainId());
        Transaction transaction;

        try
        {
            var byteArray = ByteArrayHelper.HexStringToByteArray(input.RawTransaction);
            transaction = Transaction.Parser.ParseFrom(byteArray);
            transaction.Signature = ByteString.CopyFrom(ByteArrayHelper.HexStringToByteArray(input.Signature));
        }
        catch (Exception e)
        {
            Logger.LogError("RpcRequestParsingFailed Phase={Phase} ExceptionType={ExceptionType}",
                "transaction_decoding", e.GetType().FullName);
            throw new UserFriendlyException(Error.Message[Error.InvalidParams],
                Error.InvalidParams.ToString());
        }

        if (!transaction.VerifySignature())
            throw new UserFriendlyException(Error.Message[Error.InvalidSignature],
                Error.InvalidSignature.ToString());

        using var transactionScope = RpcRequestLogScope.ForTransaction(Logger, transaction);
        RejectBlockedTransactions(new[] { transaction }, "executeRawTransaction", "before_read_only_execution", requestId: request.RequestId);

        try
        {
            var response = await CallReadOnlyAsync(transaction);
            try
            {
                var contractMethodDescriptor =
                    await GetContractMethodDescriptorAsync(transaction.To, transaction.MethodName);
                var output = contractMethodDescriptor.OutputType.Parser.ParseFrom(ByteString.CopyFrom(response));
                return JsonFormatter.ToDiagnosticString(output);
            }
            catch
            {
                return response?.ToHex();
            }
        }
        catch (Exception e)
        {
            using var detail = new StringReader(e.Message);
            throw new UserFriendlyException(Error.Message[Error.InvalidTransaction],
                Error.InvalidTransaction.ToString(), await detail.ReadLineAsync());
        }
    }

    /// <summary>
    ///     Creates an unsigned serialized transaction
    /// </summary>
    /// <param name="input"></param>
    /// <returns></returns>
    public async Task<CreateRawTransactionOutput> CreateRawTransactionAsync(CreateRawTransactionInput input)
    {
        var transaction = new Transaction
        {
            From = Address.FromBase58(input.From),
            To = Address.FromBase58(input.To),
            RefBlockNumber = input.RefBlockNumber,
            RefBlockPrefix = BlockHelper.GetRefBlockPrefix(Hash.LoadFromHex(input.RefBlockHash)),
            MethodName = input.MethodName
        };
        var methodDescriptor = await GetContractMethodDescriptorAsync(Address.FromBase58(input.To), input.MethodName);
        if (methodDescriptor == null)
            throw new UserFriendlyException(Error.Message[Error.NoMatchMethodInContractAddress],
                Error.NoMatchMethodInContractAddress.ToString());
        try
        {
            var parameters = methodDescriptor.InputType.Parser.ParseJson(input.Params);
            if (!IsValidMessage(parameters))
                throw new UserFriendlyException(Error.Message[Error.InvalidParams], Error.InvalidParams.ToString());
            transaction.Params = parameters.ToByteString();
        }
        catch
        {
            throw new UserFriendlyException(Error.Message[Error.InvalidParams], Error.InvalidParams.ToString());
        }

        return new CreateRawTransactionOutput
        {
            RawTransaction = transaction.ToByteArray().ToHex()
        };
    }

    /// <summary>
    ///     send a transaction
    /// </summary>
    /// <param name="input"></param>
    /// <returns></returns>
    public async Task<SendRawTransactionOutput> SendRawTransactionAsync(SendRawTransactionInput input)
    {
        using var request = new RpcRequestLogScope(Logger, "sendRawTransaction", _blockchainService.GetChainId());
        var transaction = Transaction.Parser.ParseFrom(ByteArrayHelper.HexStringToByteArray(input.Transaction));
        transaction.Signature = ByteString.CopyFrom(ByteArrayHelper.HexStringToByteArray(input.Signature));
        var txIds = await PublishTransactionsAsync(new[] { transaction.ToByteArray().ToHex() }, "sendRawTransaction", request.RequestId);

        var output = new SendRawTransactionOutput
        {
            TransactionId = txIds[0]
        };

        if (!input.ReturnTransaction) return output;

        var transactionDto = _objectMapper.Map<Transaction, TransactionDto>(transaction);
        var contractMethodDescriptor =
            await GetContractMethodDescriptorAsync(transaction.To, transaction.MethodName);
        if (contractMethodDescriptor == null)
            throw new UserFriendlyException(Error.Message[Error.NoMatchMethodInContractAddress],
                Error.NoMatchMethodInContractAddress.ToString());

        var parameters = contractMethodDescriptor.InputType.Parser.ParseFrom(transaction.Params);
        if (!IsValidMessage(parameters))
            throw new UserFriendlyException(Error.Message[Error.InvalidParams], Error.InvalidParams.ToString());

        transactionDto.Params = JsonFormatter.ToDiagnosticString(parameters);
        output.Transaction = transactionDto;

        return output;
    }

    /// <summary>
    ///     Broadcast a transaction
    /// </summary>
    /// <returns></returns>
    public async Task<SendTransactionOutput> SendTransactionAsync(SendTransactionInput input)
    {
        var txIds = await PublishTransactionsAsync(new[] { input.RawTransaction }, "sendTransaction");
        return new SendTransactionOutput
        {
            TransactionId = txIds[0]
        };
    }

    public async Task<SendMultiTransactionOutput> SendMultiTransactionAsync(SendMultiTransactionInput input)
    {
        using var request = new RpcRequestLogScope(Logger, "sendMultiTransaction", _blockchainService.GetChainId());
        var multiTxBytes = ByteArrayHelper.HexStringToByteArray(input.RawTransactions);
        var multiTransaction = MultiTransaction.Parser.ParseFrom(multiTxBytes);
        if (multiTransaction.VerifyFields() != MultiTransaction.ValidationStatus.Success)
        {
            throw new UserFriendlyException(Error.Message[Error.InvalidTransaction],
                Error.InvalidTransaction.ToString());
        }

        var chain = await _blockchainService.GetChainAsync();
        var currentChainTransactions = multiTransaction.Transactions
            .Select((entry, index) => new { entry.ChainId, entry.Transaction, BatchIndex = index })
            .Where(entry => entry.ChainId == chain.Id).ToList();
        RejectBlockedTransactions(currentChainTransactions.Select(entry => entry.Transaction).ToArray(),
            "sendMultiTransaction", "before_submission_descriptors",
            currentChainTransactions.Select(entry => entry.BatchIndex).ToArray(), request.RequestId);

        CryptoHelper.RecoverPublicKey(multiTransaction.Signature.ToByteArray(), multiTransaction.GetHash().ToByteArray(), out var pubkey);

        if (!await IsGatewayAddress(Address.FromPublicKey(pubkey)))
        {
            throw new UserFriendlyException(Error.Message[Error.InvalidGatewaySignature],
                Error.InvalidGatewaySignature.ToString());
        }

        var txListOfCurrentChain = currentChainTransactions
            .Select(entry => entry.Transaction.ToByteArray().ToHex()).ToArray();
        var txIds = await PublishTransactionsAsync(txListOfCurrentChain, "sendMultiTransaction", request.RequestId);

        return new SendMultiTransactionOutput
        {
            TransactionIds = txIds
        };
    }

    private async Task<bool> IsGatewayAddress(Address address)
    {
        if (string.IsNullOrEmpty(_multiTransactionOptions.GatewayAddress) &&
            string.IsNullOrEmpty(_multiTransactionOptions.GatewayContractAddress))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(_multiTransactionOptions.GatewayContractAddress))
        {
            var chain = await _blockchainService.GetChainAsync();
            var isGatewayAddressBytes = await CallReadOnlyAsync(new Transaction
            {
                From = address,
                To = Address.FromBase58(_multiTransactionOptions.GatewayContractAddress),
                MethodName = "IsGatewayAddress",
                Params = address.ToByteString(),
                RefBlockNumber = chain.BestChainHeight,
                RefBlockPrefix = BlockHelper.GetRefBlockPrefix(chain.BestChainHash)
            });
            var isGatewayAddress = new BoolValue();
            isGatewayAddress.MergeFrom(isGatewayAddressBytes);
            return isGatewayAddress.Value;
        }

        return _multiTransactionOptions.GatewayAddress == address.ToBase58();
    }

    /// <summary>
    ///     Broadcast multiple transactions
    /// </summary>
    /// <returns></returns>
    public async Task<string[]> SendTransactionsAsync(SendTransactionsInput input)
    {
        var txIds = await PublishTransactionsAsync(input.RawTransactions.Split(","), "sendTransactions");

        return txIds;
    }

    public async Task<CalculateTransactionFeeOutput> CalculateTransactionFeeAsync(CalculateTransactionFeeInput input)
    {
        using var request = new RpcRequestLogScope(Logger, "calculateTransactionFee", _blockchainService.GetChainId());
        Transaction transaction;

        try
        {
            var byteArray = ByteArrayHelper.HexStringToByteArray(input.RawTransaction);
            transaction = Transaction.Parser.ParseFrom(byteArray);
        }
        catch (Exception e)
        {
            Logger.LogError("RpcRequestParsingFailed Phase={Phase} ExceptionType={ExceptionType}",
                "transaction_decoding", e.GetType().FullName);
            throw new UserFriendlyException(Error.Message[Error.InvalidParams],
                Error.InvalidParams.ToString());
        }

        using var transactionScope = RpcRequestLogScope.ForTransaction(Logger, transaction);
        RejectBlockedTransactions(new[] { transaction }, "calculateTransactionFee", "before_fee_estimation", requestId: request.RequestId);

        try
        {
            var result = await EstimateTransactionFee(transaction);
            return result;
        }
        catch (Exception e)
        {
            using var detail = new StringReader(e.Message);
            throw new UserFriendlyException(Error.Message[Error.InvalidTransaction],
                Error.InvalidTransaction.ToString(), await detail.ReadLineAsync());
        }
    }

    private async Task<CalculateTransactionFeeOutput> EstimateTransactionFee(Transaction transaction)
    {
        var chainContext = await GetChainContextAsync();
        var executionReturnSets = await _plainTransactionExecutingService.ExecuteAsync(new TransactionExecutingDto
        {
            Transactions = new[] { transaction },
            BlockHeader = new BlockHeader
            {
                PreviousBlockHash = chainContext.BlockHash,
                Height = chainContext.BlockHeight,
                Time = TimestampHelper.GetUtcNow()
            }
        }, CancellationToken.None);
        var result = new CalculateTransactionFeeOutput();
        if (executionReturnSets.FirstOrDefault()?.Status == TransactionResultStatus.Mined)
        {
            var transactionFees =
                executionReturnSets.FirstOrDefault()?.TransactionResult.GetChargedTransactionFees();
            var resourceFees = executionReturnSets.FirstOrDefault()?.TransactionResult.GetConsumedResourceTokens();
            result.Success = true;
            result.TransactionFee = GetFeeValue(transactionFees);
            result.ResourceFee = GetFeeValue(resourceFees);
            result.TransactionFees = GetFee(transactionFees);
            result.ResourceFees = GetFee(resourceFees);
        }
        else
        {
            result.Success = false;
            result.Error = TransactionErrorResolver.TakeErrorMessage(
                executionReturnSets.FirstOrDefault()?.TransactionResult.Error, _webAppOptions.IsDebugMode);
        }

        return result;
    }

    private Dictionary<string, long> GetFeeValue(Dictionary<Address, Dictionary<string, long>> feeMap)
    {
        return feeMap?.SelectMany(pair => pair.Value)
            .GroupBy(p => p.Key)
            .ToDictionary(g => g.Key, g => g.Sum(pair => pair.Value));
    }

    private FeeDto GetFee(Dictionary<Address, Dictionary<string, long>> feeMap)
    {
        var fee = feeMap?.Select(f => new FeeDto
        {
            ChargingAddress = f.Key.ToBase58(),
            Fee = f.Value
        }).FirstOrDefault();
        
        return fee;
    }

    private async Task<string[]> PublishTransactionsAsync(string[] rawTransactions, string endpoint, string requestId = null)
    {
        using var request = new RpcRequestLogScope(Logger, endpoint, _blockchainService.GetChainId(), requestId);
        var txIds = new string[rawTransactions.Length];
        var transactions = new List<Transaction>();
        var transactionIndices = new List<int>();
        var invalidTransaction = false;
        for (var i = 0; i < rawTransactions.Length; i++)
        {
            Transaction transaction;
            try
            {
                var byteArray = ByteArrayHelper.HexStringToByteArray(rawTransactions[i]);
                transaction = Transaction.Parser.ParseFrom(byteArray);
            }
            catch
            {
                invalidTransaction = true;
                continue;
            }

            if (!IsValidMessage(transaction))
            {
                invalidTransaction = true;
            }

            transactions.Add(transaction);
            transactionIndices.Add(i);
        }

        RejectBlockedTransactions(transactions, endpoint, "before_submission_descriptors", transactionIndices, request.RequestId);
        if (invalidTransaction)
            throw new UserFriendlyException(Error.Message[Error.InvalidTransaction], Error.InvalidTransaction.ToString());

        for (var i = 0; i < transactions.Count; i++)
        {
            var transaction = transactions[i];
            using var transactionScope = RpcRequestLogScope.ForTransaction(Logger, transaction);
            var contractMethodDescriptor =
                await GetContractMethodDescriptorAsync(transaction.To, transaction.MethodName);
            if (contractMethodDescriptor == null)
                throw new UserFriendlyException(Error.Message[Error.NoMatchMethodInContractAddress],
                    Error.NoMatchMethodInContractAddress.ToString());

            var parameters = contractMethodDescriptor.InputType.Parser.ParseFrom(transaction.Params);

            if (!IsValidMessage(parameters))
                throw new UserFriendlyException(Error.Message[Error.InvalidParams], Error.InvalidParams.ToString());

            if (!transaction.VerifySignature())
                throw new UserFriendlyException(Error.Message[Error.InvalidSignature],
                    Error.InvalidSignature.ToString());

            txIds[i] = transaction.GetHash().ToHex();
        }

        foreach (var transaction in transactions)
            _transactionResultStatusCacheProvider.AddTransactionResultStatus(transaction.GetHash());

        await LocalEventBus.PublishAsync(new TransactionsReceivedEvent
        {
            Transactions = transactions
        });

        return txIds;
    }

    private void RejectBlockedTransactions(IReadOnlyList<Transaction> transactions, string endpoint,
        string phase, IReadOnlyList<int> batchIndices = null, string requestId = null)
    {
        requestId ??= Guid.NewGuid().ToString("N");
        var rejected = false;
        for (var i = 0; i < transactions.Count; i++)
        {
            var transaction = transactions[i];
            if (!SyntheticTransactionExecutionProvider.IsBlockedContract(transaction?.To))
                continue;

            rejected = true;
            Logger.LogWarning(
                "RpcRequestRejected Reason={Reason} Endpoint={Endpoint} RequestId={RequestId} " +
                "TransactionId={TransactionId} ContractAddress={ContractAddress} Method={Method} " +
                "Phase={Phase} Result={Result} BatchIndex={BatchIndex} EstimatorEntered={EstimatorEntered}",
                "blocked_contract_address", endpoint, requestId,
                transaction.VerifyFields() ? transaction.GetHash().ToHex() : null,
                transaction.To.ToBase58(), RpcRequestLogScope.BoundedMethodName(transaction.MethodName), phase, "rejected",
                batchIndices == null ? i : batchIndices[i],
                endpoint == "calculateTransactionFee" ? (bool?)false : null);
        }

        if (rejected)
            throw new UserFriendlyException(Error.Message[Error.InvalidTransaction], Error.InvalidTransaction.ToString());
    }

    private async Task<MethodDescriptor> GetContractMethodDescriptorAsync(Address contractAddress,
        string methodName, bool throwException = true)
    {
        var chain = await _blockchainService.GetChainAsync();
        var chainContext = new ChainContext
        {
            BlockHash = chain.BestChainHash,
            BlockHeight = chain.BestChainHeight
        };

        return await _transactionReadOnlyExecutionService.GetContractMethodDescriptorAsync(chainContext,
            contractAddress, methodName, throwException);
    }

    private async Task<byte[]> CallReadOnlyAsync(Transaction tx)
    {
        var chainContext = await GetChainContextAsync();

        var trace = await _transactionReadOnlyExecutionService.ExecuteAsync(chainContext, tx,
            DateTime.UtcNow.ToTimestamp());

        if (!string.IsNullOrEmpty(trace.Error))
            throw new Exception(trace.Error);

        return trace.ReturnValue.ToByteArray();
    }

    private async Task<ChainContext> GetChainContextAsync()
    {
        var chain = await _blockchainService.GetChainAsync();
        var chainContext = new ChainContext
        {
            BlockHash = chain.BestChainHash,
            BlockHeight = chain.BestChainHeight
        };
        return chainContext;
    }

    private bool IsValidMessage(IMessage message)
    {
        try
        {
            JsonFormatter.ToDiagnosticString(message);
        }
        catch
        {
            return false;
        }

        return true;
    }
}
