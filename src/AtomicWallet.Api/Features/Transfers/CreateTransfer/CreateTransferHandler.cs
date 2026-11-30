using System.Text.Json;
using AtomicWallet.Api.Common.Idempotency;
using AtomicWallet.Api.Common.Persistence;
using AtomicWallet.Api.Common.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace AtomicWallet.Api.Features.Transfers.CreateTransfer;

public class CreateTransferHandler(
    WalletDbContext dbContext,
    IdempotencyService idempotencyService)
{
    public async Task<TransferResult> HandleAsync(
        string idempotencyKey,
        CreateTransferRequest request,
        CancellationToken ct = default)
    {
        var requestHash = IdempotencyService.ComputeRequestHash(request);
        var lockResult = await idempotencyService.TryAcquireLockAsync(idempotencyKey, requestHash, ct);
        
        try
        {
            if (lockResult.Outcome is not IdempotencyOutcome.Acquired)
            {
                return HandleTransferResultResponse(lockResult);
            }

            if (request.SourceAccountId != request.DestinationAccountId && request.Amount > 0)
                return await CreateTransfer(idempotencyKey, request, ct);
            
            await idempotencyService.ReleaseLockAsync(idempotencyKey, ct);
            return new TransferResult(TransferStatus.BusinessError, StatusCodes.Status422UnprocessableEntity, null, "La cuenta de origen y destino no pueden ser la misma y el monto debe ser mayor a cero.");
        }
        catch (DbUpdateConcurrencyException ex)
        {
            throw; // Relanza la excepción para que Polly la maneje en el Paso 5.
        }
        catch (InvalidOperationException ex)
        {
            await idempotencyService.ReleaseLockAsync(idempotencyKey, ct);
            return new TransferResult(TransferStatus.BusinessError, StatusCodes.Status422UnprocessableEntity, null,
                ex.Message);
        }
        catch (Exception ex)
        {
            await idempotencyService.ReleaseLockAsync(idempotencyKey, ct);
            throw;
        }
    }

    private static TransferResult HandleTransferResultResponse(IdempotencyLockResult lockResult)
    {
        return lockResult.Outcome switch
        {
            IdempotencyOutcome.PayloadMismatch => new TransferResult(TransferStatus.PayloadMismatch,
                StatusCodes.Status422UnprocessableEntity, null,
                "Ya existe una transferencia diferente procesandose con el misma llave de idempotencia."),
            IdempotencyOutcome.ConflictInProgress => new TransferResult(TransferStatus.ConflictInProgress,
                StatusCodes.Status409Conflict, null,
                "Otra transferencia con la misma llave de idempotencia está siendo procesada actualmente."),
            IdempotencyOutcome.AlreadyCompleted => new TransferResult(TransferStatus.Replayed,
                lockResult.CachedStatusCode ?? StatusCodes.Status201Created, lockResult.CachedResponsePayload, null),
            _ => throw new InvalidOperationException($"Resultado de idempotencia inesperado: {lockResult.Outcome}")
        };
    }

    private async Task<TransferResult> CreateTransfer(string idempotencyKey, CreateTransferRequest request, CancellationToken ct)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);

        var accountIds = new[] { request.SourceAccountId, request.DestinationAccountId }.OrderBy(id => id)
            .ToArray();
        var accounts = await dbContext.Accounts.Where(a => accountIds.Contains(a.Id)).OrderBy(a => a.Id)
            .ToListAsync(ct);

        var sourceAccount = accounts.FirstOrDefault(a => a.Id == request.SourceAccountId);
        var destinationAccount = accounts.FirstOrDefault(a => a.Id == request.DestinationAccountId);

        if (sourceAccount is null || destinationAccount is null)
            throw new InvalidOperationException("Una o ambas cuentas no existen.");

        if (!sourceAccount.Currency.Equals(request.Currency, StringComparison.OrdinalIgnoreCase)
            || !destinationAccount.Currency.Equals(request.Currency, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Las cuentas deben tener la misma moneda que la transferencia.");

        sourceAccount.Debit(request.Amount);
        destinationAccount.Credit(request.Amount);

        var transfer = new Transfer(idempotencyKey, request.SourceAccountId, request.DestinationAccountId,
            request.Amount, request.Currency, request.Reference);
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
        if (idempotencyRecord is not null)
        {
            idempotencyRecord.MarkAsCompleted(StatusCodes.Status201Created, responseJson);
        }

        await dbContext.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        return new TransferResult(TransferStatus.Created, StatusCodes.Status201Created, responseJson);
    }
}
