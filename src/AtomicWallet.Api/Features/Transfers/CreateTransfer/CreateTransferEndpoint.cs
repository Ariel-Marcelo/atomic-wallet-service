using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;

namespace AtomicWallet.Api.Features.Transfers.CreateTransfer;

public static partial class CreateTransferEndpoint
{
    private const int MaxIdempotencyKeyLength = 100;

    [GeneratedRegex(@"^[a-zA-Z0-9\-_.:]+$")]
    private static partial Regex IdempotencyKeyPattern();

    public static void MapTransferEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/v1/transfers", async (
            [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
            CreateTransferRequest request,
            CreateTransferHandler handler,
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

            var result = await handler.HandleAsync(normalizedKey, request, ct);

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
}
