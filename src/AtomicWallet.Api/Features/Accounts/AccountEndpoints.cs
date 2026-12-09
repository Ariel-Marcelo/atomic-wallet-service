using AtomicWallet.Api.Common.Persistence;
using AtomicWallet.Api.Common.Persistence.Entities;
using Microsoft.Data.SqlClient;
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
    private const decimal MaxMonetaryAmount = 99_999_999_999_999.9999m;

    public static void MapAccountEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/accounts").WithTags("Accounts");

        group.MapPost("/", async (CreateAccountRequest request, WalletDbContext dbContext, CancellationToken ct) =>
        {
            var validationError = ValidateCreateAccountRequest(request);
            if (validationError is not null)
                return Results.BadRequest(new { Error = validationError });

            var account = new Account(
                request.AccountNumber,
                request.OwnerName,
                request.InitialBalance,
                request.Currency);

            try
            {
                dbContext.Accounts.Add(account);
                await dbContext.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2627 or 2601 })
            {
                return Results.Conflict(new { Error = $"La cuenta '{account.AccountNumber}' ya existe." });
            }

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

    private static string? ValidateCreateAccountRequest(CreateAccountRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.AccountNumber) || request.AccountNumber.Trim().Length > 30)
            return "El número de cuenta es obligatorio y no puede superar los 30 caracteres.";

        if (string.IsNullOrWhiteSpace(request.OwnerName) || request.OwnerName.Trim().Length > 150)
            return "El titular de la cuenta es obligatorio y no puede superar los 150 caracteres.";

        if (string.IsNullOrWhiteSpace(request.Currency) || request.Currency.Trim().Length != 3)
            return "La moneda debe ser un código ISO 4217 válido de 3 letras (ej. USD, PEN, EUR).";

        if (request.InitialBalance < 0 || request.InitialBalance > MaxMonetaryAmount)
            return "El saldo inicial debe ser mayor o igual a cero y estar dentro del rango permitido.";

        if (decimal.Round(request.InitialBalance, 4) != request.InitialBalance)
            return "El saldo inicial no puede tener más de 4 decimales.";

        return null;
    }
}
