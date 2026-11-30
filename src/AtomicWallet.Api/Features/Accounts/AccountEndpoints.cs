using AtomicWallet.Api.Common.Persistence;
using AtomicWallet.Api.Common.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace AtomicWallet.Api.Features.Accounts;

public sealed record CreateAccountRequest(
    string AccountNumber,
    string OwnerName,
    decimal InitialBalance,
    string Currency);

public sealed record AccountResponse(
    Guid Id,
    string AccountNumber,
    string OwnerName,
    decimal Balance,
    string Currency,
    DateTime UpdatedAt);

public static class AccountEndpoints
{
    public static void MapAccountEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/accounts").WithTags("Accounts");

        group.MapPost("/", async (CreateAccountRequest request, WalletDbContext dbContext, CancellationToken ct) =>
        {
            var exists = await dbContext.Accounts
                .AnyAsync(a => a.AccountNumber == request.AccountNumber.Trim(), ct);

            if (exists)
                return Results.Conflict(new { Error = $"La cuenta '{request.AccountNumber}' ya existe." });

            var account = new Account(
                request.AccountNumber,
                request.OwnerName,
                request.InitialBalance,
                request.Currency);

            dbContext.Accounts.Add(account);
            await dbContext.SaveChangesAsync(ct);

            var response = new AccountResponse(
                account.Id,
                account.AccountNumber,
                account.OwnerName,
                account.Balance,
                account.Currency,
                account.UpdatedAt);

            return Results.Created($"/api/v1/accounts/{account.Id}", response);
        });

        group.MapGet("/{id:guid}", async (Guid id, WalletDbContext dbContext, CancellationToken ct) =>
        {
            var account = await dbContext.Accounts
                .AsNoTracking()
                .FirstOrDefaultAsync(a => a.Id == id, ct);

            if (account is null)
                return Results.NotFound();

            return Results.Ok(new AccountResponse(
                account.Id,
                account.AccountNumber,
                account.OwnerName,
                account.Balance,
                account.Currency,
                account.UpdatedAt));
        });
    }
}
