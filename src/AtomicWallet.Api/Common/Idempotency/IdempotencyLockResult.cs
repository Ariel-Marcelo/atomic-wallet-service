namespace AtomicWallet.Api.Common.Idempotency;

public enum IdempotencyOutcome
{
    Acquired = 1,          // Llave libre (o lock huérfano expirado reclamado) -> Procesar transferencia
    ConflictInProgress = 2,// Otro hilo la está procesando ahora mismo -> Responder 409 Conflict
    AlreadyCompleted = 3,  // Ya terminó antes -> Devolver el ResponsePayload guardado (200/201)
    PayloadMismatch = 4,    // Misma llave pero cambiaron el monto o cuentas -> Responder 422 Unprocessable Entity
    UnknowError = 5
}

public sealed record IdempotencyLockResult(
    IdempotencyOutcome Outcome,
    int? CachedStatusCode = null,
    string? CachedResponsePayload = null)
{
    public static IdempotencyLockResult Acquired() =>
        new(IdempotencyOutcome.Acquired);

    public static IdempotencyLockResult ConflictInProgress() =>
        new(IdempotencyOutcome.ConflictInProgress);

    public static IdempotencyLockResult AlreadyCompleted(int statusCode, string responsePayload) =>
        new(IdempotencyOutcome.AlreadyCompleted, statusCode, responsePayload);

    public static IdempotencyLockResult PayloadMismatch() =>
        new(IdempotencyOutcome.PayloadMismatch);
    
    public static IdempotencyLockResult UnknowError(int statusCode, string error) =>
        new(IdempotencyOutcome.UnknowError, statusCode, error);
}
