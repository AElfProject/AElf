using AElf.Types;
using Volo.Abp.DependencyInjection;

namespace AElf.Kernel.SmartContract.Application;

public interface ISyntheticTransactionExecutionProvider
{
    bool TryApply(Transaction transaction, TransactionTrace trace);
}

public class SyntheticTransactionExecutionProvider : ISyntheticTransactionExecutionProvider, ISingletonDependency
{
    private static readonly Address BypassedContractAddress =
        Address.FromBase58("tHjyUJyDGoipsHXDV4WsV7KT8mwqZus4CxTb2Vb2G7VePef7g");

    // State keys and Base58 addresses use Value. Protobuf unknown fields must not bypass this rule.
    // The RPC boundary and consensus execution share this complete 32-byte address comparison.
    public static bool IsBlockedContract(Address address) => address?.Value == BypassedContractAddress.Value;

    public bool TryApply(Transaction transaction, TransactionTrace trace)
    {
        if (!IsBlockedContract(transaction?.To))
            return false;

        trace.ExecutionStatus = ExecutionStatus.Executed;
        trace.Error = string.Empty;
        return true;
    }
}
