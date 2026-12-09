namespace AtomicWallet.Api.Common.Domain;

public class DomainException(string errorCode, string publicMessage) : Exception(publicMessage)
{
    public string ErrorCode { get; } = errorCode;
}

public sealed class InsufficientFundsException(
    string accountNumber,
    decimal currentBalance,
    decimal requestedAmount)
    : DomainException("INSUFFICIENT_FUNDS", "Fondos insuficientes para completar la transferencia.")
{
    public string AccountNumber { get; } = accountNumber;
    public decimal CurrentBalance { get; } = currentBalance;
    public decimal RequestedAmount { get; } = requestedAmount;
}
