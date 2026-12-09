namespace AtomicWallet.Api.Features.Transfers.CreateTransfer;

public sealed record CreateTransferRequest(
    Guid SourceAccountId,
    Guid DestinationAccountId,
    decimal Amount,
    string Currency,
    string Reference);

public sealed record CreateTransferResponse(
    Guid TransferId,
    Guid SourceAccountId,
    Guid DestinationAccountId,
    decimal Amount,
    string Currency,
    decimal SourceBalanceAfter,
    decimal DestinationBalanceAfter,
    DateTime CreatedAt);

public enum TransferStatus
{
    Created = 1,
    Replayed = 2,          // Idempotencia: ya se había completado antes
    ConflictInProgress = 3,// Idempotencia: otro hilo la está ejecutando ahora mismo
    PayloadMismatch = 4,   // Idempotencia: misma llave con distinto payload
    BusinessError = 5,      // Cuenta no encontrada, moneda distinta o fondos insuficientes
    ConcurrencyError = 6    // Error de concurrencia
}

public sealed record TransferResult(
    TransferStatus Status,
    int HttpStatusCode,
    string? JsonPayload = null,
    string? ErrorMessage = null,
    string? ErrorCode = null);
