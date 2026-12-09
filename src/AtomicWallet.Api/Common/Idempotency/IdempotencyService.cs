using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AtomicWallet.Api.Common.Persistence;
using AtomicWallet.Api.Common.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace AtomicWallet.Api.Common.Idempotency;

public class IdempotencyService(WalletDbContext dbContext, TimeProvider timeProvider)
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
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var idempotencyRecord = new IdempotencyRecord(idempotencyKey, requestHash, _defaultLockDuration, now);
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
    }

    private async Task<IdempotencyLockResult> HandleIdempotencyLockResult(string idempotencyKey, string requestHash,
        CancellationToken ct,
        IdempotencyRecord idempotencyRecord)
    {
        dbContext.Entry(idempotencyRecord).State = EntityState.Detached;
        var existingRecord = await dbContext.IdempotencyRecords
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.IdempotencyKey == idempotencyKey, ct);
        if (existingRecord is null)
            return IdempotencyLockResult.ConflictInProgress();
        if (existingRecord.RequestHash != requestHash)
            return IdempotencyLockResult.PayloadMismatch();
        if (existingRecord.Status == IdempotencyStatus.Completed)
            return IdempotencyLockResult.AlreadyCompleted(existingRecord.StatusCode ?? StatusCodes.Status201Created,
                existingRecord.ResponsePayload ?? string.Empty);

        var now = timeProvider.GetUtcNow().UtcDateTime;
        if (!existingRecord.IsLockExpired(now)) return IdempotencyLockResult.ConflictInProgress();

        var newLock = now.Add(_defaultLockDuration);
        var claimed = await dbContext.IdempotencyRecords
            .Where(r => r.IdempotencyKey == idempotencyKey
                        && r.Status == IdempotencyStatus.InProgress
                        && r.LockedUntil == existingRecord.LockedUntil)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.LockedUntil, newLock), ct);

        return claimed == 1
            ? IdempotencyLockResult.Acquired()
            : IdempotencyLockResult.ConflictInProgress();
    }

    public async Task ReleaseLockAsync(string idempotencyKey, CancellationToken ct = default)
    {
        await dbContext.IdempotencyRecords
            .Where(r => r.IdempotencyKey == idempotencyKey && r.Status == IdempotencyStatus.InProgress)
            .ExecuteDeleteAsync(ct);
    }

    private static bool IsUniqueConstraintViolation(DbUpdateException exception)
    {
        return exception.InnerException is Microsoft.Data.SqlClient.SqlException { Number: 2627 or 2601 };
    }
}