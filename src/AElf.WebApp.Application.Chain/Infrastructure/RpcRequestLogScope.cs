using System;
using System.Collections.Generic;
using System.Diagnostics;
using AElf.Types;
using Microsoft.Extensions.Logging;

namespace AElf.WebApp.Application.Chain.Infrastructure;

// A fresh server-side identifier for every application-service call, including repeated simulations.
internal sealed class RpcRequestLogScope : IDisposable
{
    private readonly IDisposable _scope;

    public RpcRequestLogScope(ILogger logger, string endpoint, int chainId, string requestId = null)
    {
        RequestId = requestId ?? Guid.NewGuid().ToString("N");
        _scope = logger.BeginScope(new Dictionary<string, object>
        {
            ["RequestId"] = RequestId,
            ["Endpoint"] = endpoint,
            ["ChainId"] = chainId,
            ["TraceId"] = Activity.Current?.TraceId.ToString()
        });
    }

    public string RequestId { get; }
    public void Dispose() => _scope?.Dispose();

    public static IDisposable ForTransaction(ILogger logger, Transaction transaction) =>
        logger.BeginScope(new Dictionary<string, object>
        {
            ["TransactionId"] = transaction.VerifyFields() ? transaction.GetHash().ToHex() : null,
            ["ContractAddress"] = transaction.To?.Value.Length == AElfConstants.AddressHashLength
                ? transaction.To.ToBase58() : null,
            ["Method"] = BoundedMethodName(transaction.MethodName)
        });

    public static string BoundedMethodName(string method)
    {
        if (method == null) return null;
        var bounded = method.Length > 128 ? method.Substring(0, 128) : method;
        return bounded.Replace('\r', ' ').Replace('\n', ' ');
    }
}
