using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;

namespace AtomicWallet.Api.Features.Transfers.CreateTransfer;

public static partial class CreateTransferEndpoint
{
    private const int MaxIdempotencyKeyLength = 100;
    private const int MaxReferenceLength = 250;
    private const decimal MaxTransferAmount = 99_999_999_999_999.9999m;

    [GeneratedRegex(@"^[a-zA-Z0-9\-_.:]+$")]
    private static partial Regex IdempotencyKeyPattern();

    public static void MapTransferEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/transfers", async (
            [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
            CreateTransferRequest request,
            CreateTransferHandler handler,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(idempotencyKey))
            {
                return Results.BadRequest(new { Error = "El header 'Idempotency-Key' es obligatorio." });
            }

            var normalizedKey = idempotencyKey.Trim();
            if (normalizedKey.Length > MaxIdempotencyKeyLength || !IdempotencyKeyPattern().IsMatch(normalizedKey))
            {
                return Results.BadRequest(new
                {
                    Error = $"El header 'Idempotency-Key' debe tener como máximo {MaxIdempotencyKeyLength} caracteres y contener solo letras, números o los símbolos '-', '_', '.', ':'."
                });
            }

            var validationError = ValidateTransferRequest(request);
            if (validationError is not null)
            {
                return Results.BadRequest(new { Error = validationError });
            }

            var result = await handler.HandleAsync(normalizedKey, request, ct);

            if (result.Status == TransferStatus.Replayed)
            {
                httpContext.Response.Headers["Idempotent-Replayed"] = "true";
            }

            return result.Status switch
            {
                TransferStatus.Created or TransferStatus.Replayed => Results.Content(result.JsonPayload!,
                    "application/json", statusCode: result.HttpStatusCode),
                TransferStatus.ConflictInProgress => Results.Conflict(new { result.ErrorCode, Error = result.ErrorMessage }),
                TransferStatus.PayloadMismatch => Results.UnprocessableEntity(new { result.ErrorCode, Error = result.ErrorMessage }),
                TransferStatus.BusinessError => Results.UnprocessableEntity(new { result.ErrorCode, Error = result.ErrorMessage }),
                TransferStatus.ConcurrencyError => Results.Json(new { result.ErrorCode, Error = result.ErrorMessage }, statusCode: StatusCodes.Status503ServiceUnavailable),
                _ => throw new InvalidOperationException($"Estado de transferencia inesperado: {result.Status}")
            };
        })
        .WithTags("Transfers");
    }

    private static string? ValidateTransferRequest(CreateTransferRequest request)
    {
        if (request.SourceAccountId == Guid.Empty || request.DestinationAccountId == Guid.Empty)
            return "Los identificadores de cuenta de origen y destino son obligatorios.";

        if (Math.Abs(request.Amount) > MaxTransferAmount)
            return "El monto excede el límite permitido.";

        if (decimal.Round(request.Amount, 4) != request.Amount)
            return "El monto no puede tener más de 4 decimales.";

        if (string.IsNullOrWhiteSpace(request.Currency) || request.Currency.Trim().Length != 3)
            return "La moneda debe ser un código ISO 4217 válido de 3 letras (ej. USD, PEN, EUR).";

        if (string.IsNullOrWhiteSpace(request.Reference) || request.Reference.Trim().Length > MaxReferenceLength)
            return $"La referencia es obligatoria y no puede superar los {MaxReferenceLength} caracteres.";

        return null;
    }
}
