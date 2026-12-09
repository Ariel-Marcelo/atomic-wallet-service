using System.Globalization;
using System.Text.Json;
using AtomicWallet.Api.Common.Domain;
using AtomicWallet.Api.Common.Idempotency;
using AtomicWallet.Api.Common.Persistence;
using AtomicWallet.Api.Common.Persistence.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Polly;
using Polly.Retry;
using Polly.Timeout;

namespace AtomicWallet.Api.Features.Transfers.CreateTransfer;

public class CreateTransferHandler(
    WalletDbContext dbContext,
    IdempotencyService idempotencyService,
    ILogger<CreateTransferHandler> logger
)
{
    public async Task<TransferResult> HandleAsync(
        string idempotencyKey,
        CreateTransferRequest request,
        CancellationToken ct = default)
    {
        var canonicalPayload = new
        {
            request.SourceAccountId,
            request.DestinationAccountId,
            Amount = NormalizeAmount(request.Amount),
            Currency = request.Currency?.Trim().ToUpperInvariant() ?? string.Empty,
            Reference = request.Reference?.Trim() ?? string.Empty
        };
        var requestHash = IdempotencyService.ComputeRequestHash(canonicalPayload);
        var lockResult = await idempotencyService.TryAcquireLockAsync(idempotencyKey, requestHash, ct);
        
        
        if (lockResult.Outcome is not IdempotencyOutcome.Acquired)
        {
            return HandleTransferResultResponse(lockResult);
        }


        try
        {
            if (request.SourceAccountId != request.DestinationAccountId && request.Amount > 0)
            {
                ResiliencePipeline pipeline;
                pipeline = new ResiliencePipelineBuilder()
                    .AddTimeout(TimeSpan.FromSeconds(10))
                    .AddRetry(new RetryStrategyOptions()
                    {
                        MaxRetryAttempts = 5,
                        Delay = TimeSpan.FromMilliseconds(50),
                        BackoffType = DelayBackoffType.Exponential,
                        UseJitter = true,
                        ShouldHandle = new PredicateBuilder()
                            .Handle<DbUpdateConcurrencyException>()
                            .Handle<DbUpdateException>(IsDeadlock)
                            .Handle<SqlException>(IsDeadlock),
                        OnRetry = args =>
                        {
                            logger.LogWarning(
                                "Colisión optimista o deadlock en intento {Attempt} para llave {IdempotencyKey}. Reintentando en {DelayMs}ms",
                                args.AttemptNumber + 1,
                                idempotencyKey,
                                args.RetryDelay.TotalMilliseconds);
                            dbContext.ChangeTracker.Clear();
                            return ValueTask.CompletedTask;
                        }
                    })
                    .Build();

                return await pipeline.ExecuteAsync(
                    async cancellationToken => await CreateTransfer(idempotencyKey, request, cancellationToken), ct);
            }

            await idempotencyService.ReleaseLockAsync(idempotencyKey, CancellationToken.None);
            return new TransferResult(TransferStatus.BusinessError, StatusCodes.Status422UnprocessableEntity, null,
                "La cuenta de origen y destino no pueden ser la misma y el monto debe ser mayor a cero.",
                "INVALID_TRANSFER");
        }
        catch (Exception ex) when (ex is DbUpdateConcurrencyException || IsDeadlock(ex))
        {
            // Solo si Polly agotó sus reintentos por colisión optimista o deadlock (SQL 1205)
            await idempotencyService.ReleaseLockAsync(idempotencyKey, CancellationToken.None);
            return new TransferResult(TransferStatus.ConcurrencyError, StatusCodes.Status503ServiceUnavailable, null,
                "Alta contención sobre la cuenta. Intente nuevamente con la misma llave de idempotencia.",
                "HIGH_CONTENTION");
        }
        catch (TimeoutRejectedException)
        {
            logger.LogWarning(
                "Tiempo de espera agotado al procesar la transferencia para llave {IdempotencyKey}",
                idempotencyKey);
            await idempotencyService.ReleaseLockAsync(idempotencyKey, CancellationToken.None);
            return new TransferResult(TransferStatus.ConcurrencyError, StatusCodes.Status503ServiceUnavailable, null,
                "Tiempo de espera agotado al procesar la transferencia. Intente nuevamente con la misma llave de idempotencia.",
                "TRANSFER_TIMEOUT");
        }
        catch (DomainException ex)
        {
            if (ex is InsufficientFundsException insufficientFunds)
            {
                logger.LogWarning(
                    "Fondos insuficientes en cuenta {AccountNumber} (Saldo: {Balance}, Solicitado: {Requested}) para llave {IdempotencyKey}",
                    insufficientFunds.AccountNumber,
                    insufficientFunds.CurrentBalance,
                    insufficientFunds.RequestedAmount,
                    idempotencyKey);
            }
            else
            {
                logger.LogWarning(
                    "Error de dominio {ErrorCode} para llave {IdempotencyKey}: {Message}",
                    ex.ErrorCode,
                    idempotencyKey,
                    ex.Message);
            }

            await idempotencyService.ReleaseLockAsync(idempotencyKey, CancellationToken.None);
            return new TransferResult(TransferStatus.BusinessError, StatusCodes.Status422UnprocessableEntity, null,
                ex.Message, ex.ErrorCode);
        }
        catch (Exception)
        {
            await idempotencyService.ReleaseLockAsync(idempotencyKey, CancellationToken.None);
            throw;
        }
    }

    private static TransferResult HandleTransferResultResponse(IdempotencyLockResult lockResult)
    {
        return lockResult.Outcome switch
        {
            IdempotencyOutcome.PayloadMismatch => new TransferResult(TransferStatus.PayloadMismatch,
                StatusCodes.Status422UnprocessableEntity, null,
                "La llave de idempotencia ya fue utilizada con parámetros diferentes.",
                "IDEMPOTENCY_PAYLOAD_MISMATCH"),
            IdempotencyOutcome.ConflictInProgress => new TransferResult(TransferStatus.ConflictInProgress,
                StatusCodes.Status409Conflict, null,
                "Otra transferencia con la misma llave de idempotencia está siendo procesada actualmente.",
                "IDEMPOTENCY_CONFLICT"),
            IdempotencyOutcome.AlreadyCompleted => new TransferResult(TransferStatus.Replayed,
                lockResult.CachedStatusCode ?? StatusCodes.Status201Created, lockResult.CachedResponsePayload, null),
            _ => throw new InvalidOperationException($"Resultado de idempotencia inesperado: {lockResult.Outcome}")
        };
    }

    private async Task<TransferResult> CreateTransfer(string idempotencyKey, CreateTransferRequest request,
        CancellationToken ct)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);

        var accountIds = new[] { request.SourceAccountId, request.DestinationAccountId }.OrderBy(id => id)
            .ToArray();
        var accounts = await dbContext.Accounts.Where(a => accountIds.Contains(a.Id)).OrderBy(a => a.Id)
            .ToListAsync(ct);

        var sourceAccount = accounts.FirstOrDefault(a => a.Id == request.SourceAccountId);
        var destinationAccount = accounts.FirstOrDefault(a => a.Id == request.DestinationAccountId);

        if (sourceAccount is null || destinationAccount is null)
            throw new DomainException("ACCOUNT_NOT_FOUND", "No se pudo procesar la transferencia con las cuentas indicadas.");

        var normalizedCurrency = request.Currency.Trim();
        var normalizedReference = request.Reference.Trim();

        if (!sourceAccount.Currency.Equals(normalizedCurrency, StringComparison.OrdinalIgnoreCase)
            || !destinationAccount.Currency.Equals(normalizedCurrency, StringComparison.OrdinalIgnoreCase))
            throw new DomainException("CURRENCY_MISMATCH", "Las cuentas deben tener la misma moneda que la transferencia.");

        sourceAccount.Debit(request.Amount);
        destinationAccount.Credit(request.Amount);

        var transfer = new Transfer(idempotencyKey, request.SourceAccountId, request.DestinationAccountId,
            request.Amount, normalizedCurrency, normalizedReference);
        dbContext.Transfers.Add(transfer);

        var debitEntry = new LedgerEntry(transfer.Id, sourceAccount.Id, LedgerEntryType.Debit, -request.Amount,
            sourceAccount.Balance);
        var creditEntry = new LedgerEntry(transfer.Id, destinationAccount.Id, LedgerEntryType.Credit,
            request.Amount, destinationAccount.Balance);
        dbContext.LedgerEntries.AddRange(debitEntry, creditEntry);

        var response = new CreateTransferResponse(
            transfer.Id,
            sourceAccount.Id,
            destinationAccount.Id,
            request.Amount,
            transfer.Currency,
            sourceAccount.Balance,
            destinationAccount.Balance,
            transfer.CreatedAt);

        var responseJson = JsonSerializer.Serialize(response);

        var idempotencyRecord =
            await dbContext.IdempotencyRecords.FirstOrDefaultAsync(r => r.IdempotencyKey == idempotencyKey, ct);
        if (idempotencyRecord is null || idempotencyRecord.Status != IdempotencyStatus.InProgress)
        {
            throw new InvalidOperationException(
                $"No se puede confirmar la transferencia: el registro de idempotencia '{idempotencyKey}' no existe o ya no está en estado InProgress.");
        }

        idempotencyRecord.MarkAsCompleted(StatusCodes.Status201Created, responseJson);

        await dbContext.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        return new TransferResult(TransferStatus.Created, StatusCodes.Status201Created, responseJson);
    }

    private static bool IsDeadlock(Exception ex) =>
        ex is SqlException { Number: 1205 } || ex.InnerException is SqlException { Number: 1205 };

    private static string NormalizeAmount(decimal amount) =>
        (amount == 0 ? 0m : amount).ToString("0.############################", CultureInfo.InvariantCulture);
}