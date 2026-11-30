using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AtomicWallet.Api.Common.Persistence;
using AtomicWallet.Api.Common.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace AtomicWallet.Api.Common.Idempotency;

public class IdempotencyService(WalletDbContext dbContext)
{
    private static readonly TimeSpan _defaultLockDuration = TimeSpan.FromSeconds(30);

    public static string ComputeRequestHash<T>(T requestPayload)
    {
        var json = JsonSerializer.Serialize(requestPayload);
        var jsonBytes = Encoding.UTF8.GetBytes(json);
        var hashBytes = SHA256.HashData(jsonBytes);
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }

    public async Task<IdempotencyLockResult> TryAcquireLockAsync(
        string idempotencyKey,
        string requestHash,
        CancellationToken ct = default)
    {
        var idempotencyRecord = new IdempotencyRecord(idempotencyKey, requestHash, _defaultLockDuration);
        try
        {
            dbContext.IdempotencyRecords.Add(idempotencyRecord);
            await dbContext.SaveChangesAsync(ct);
            return IdempotencyLockResult.Acquired();
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            return await HandleIdempotencyLockResult(idempotencyKey, requestHash, ct, idempotencyRecord);
        }
        catch (Exception ex)
        {
            return IdempotencyLockResult.UnknowError(StatusCodes.Status500InternalServerError,
                $"Error inesperado al procesar request key {idempotencyKey}");
        }
    }

    private async Task<IdempotencyLockResult> HandleIdempotencyLockResult(string idempotencyKey, string requestHash,
        CancellationToken ct,
        IdempotencyRecord idempotencyRecord)
    {
        dbContext.Entry(idempotencyRecord).State = EntityState.Detached;
        var existingRecord =
            await dbContext.IdempotencyRecords.FirstOrDefaultAsync(r => r.IdempotencyKey == idempotencyKey, ct);
        if (existingRecord is null)
            return IdempotencyLockResult.ConflictInProgress();
        if (existingRecord.RequestHash != requestHash)
            return IdempotencyLockResult.PayloadMismatch();
        if (existingRecord.Status == IdempotencyStatus.Completed)
            return IdempotencyLockResult.AlreadyCompleted(existingRecord.StatusCode ?? 200,
                existingRecord.ResponsePayload ?? string.Empty);
        if (!existingRecord.IsLockExpired()) return IdempotencyLockResult.ConflictInProgress();

        existingRecord.RenewLock(_defaultLockDuration);
        await dbContext.SaveChangesAsync(ct);
        return IdempotencyLockResult.Acquired();
    }

    public async Task ReleaseLockAsync(string idempotencyKey, CancellationToken ct = default)
    {
        await dbContext.IdempotencyRecords
            .Where(r => r.IdempotencyKey == idempotencyKey && r.Status == IdempotencyStatus.InProgress)
            .ExecuteDeleteAsync(ct);
    }

    private static bool IsUniqueConstraintViolation(DbUpdateException exception)
    {
        if (exception.InnerException is Microsoft.Data.SqlClient.SqlException sqlEx)
        {
            return sqlEx.Number is 2627 or 2601;
        }

        ;
        return false;
    }
}