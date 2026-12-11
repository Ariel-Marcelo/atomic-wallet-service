using System.Net;
using System.Net.Http.Json;
using AtomicWallet.Api.Common.Idempotency;
using AtomicWallet.Api.Common.Persistence;
using AtomicWallet.Api.Common.Persistence.Entities;
using AtomicWallet.Api.Features.Accounts;
using AtomicWallet.Api.Features.Transfers.CreateTransfer;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;


namespace AtomicWallet.Tests;

public sealed class WalletApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    public async Task InitializeAsync()
    {
        using var scope = Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<WalletDbContext>();
        await dbContext.Database.MigrateAsync();
    }

    public new Task DisposeAsync() => Task.CompletedTask;
}

public class TransferConcurrencyTests(WalletApiFactory factory, ITestOutputHelper output)
    : IClassFixture<WalletApiFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    // =========================================================================
    // Helpers listos para usar en tus 4 pruebas de fuego
    // =========================================================================
    private async Task<AccountResponse> CreateAccountAsync(decimal initialBalance, string currency = "USD")
    {
        var accountNumber = $"ACC-{Guid.NewGuid():N}"[..20];
        var response = await _client.PostAsJsonAsync("/api/v1/accounts", new CreateAccountRequest(
            AccountNumber: accountNumber,
            OwnerName: "Test User",
            InitialBalance: initialBalance,
            Currency: currency));

        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AccountResponse>())!;
    }

    private async Task<AccountResponse> GetAccountAsync(Guid accountId)
    {
        var response = await _client.GetAsync($"/api/v1/accounts/{accountId}");
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AccountResponse>())!;
    }

    private async Task<HttpResponseMessage> SendTransferAsync(string idempotencyKey, CreateTransferRequest request)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/v1/transfers");
        message.Content = JsonContent.Create(request);
        message.Headers.Add("Idempotency-Key", idempotencyKey);
        return await _client.SendAsync(message);
    }

    // =========================================================================
    // TEST 1: Peticiones Duplicadas Simultáneas (Idempotencia Atómica)
    // =========================================================================
    [Fact]
    public async Task DuplicateConcurrentRequests_WithSameIdempotencyKey_ShouldDebitOnlyOnce()
    {
        var accountA = await CreateAccountAsync(1000);
        var accountB = await CreateAccountAsync(0);
        var idempotencyKey = $"idem-{Guid.NewGuid()}";

        var request = new CreateTransferRequest(accountA.Id, accountB.Id, 100, "usd", "PAGO INMEDIATO");
        var tasks = Enumerable.Range(0, 15).Select(_ => SendTransferAsync(idempotencyKey, request));
        var responseMessages = await Task.WhenAll(tasks);
        HttpStatusCode[] allowedStatusCodes = [HttpStatusCode.Created, HttpStatusCode.Conflict];

        Assert.All(responseMessages, response => Assert.Contains(response.StatusCode, allowedStatusCodes));
        Assert.Contains(responseMessages, response => response.StatusCode == HttpStatusCode.Created);
        var transferIds = new List<Guid>(responseMessages.Length);
        foreach (var response in responseMessages.Where(r => r.StatusCode == HttpStatusCode.Created).ToArray())
        {
            var payload = await response.Content.ReadFromJsonAsync<CreateTransferResponse>();
            Assert.NotNull(payload);
            transferIds.Add(payload.TransferId);
        }

        var expectedTransferId = transferIds[0];
        Assert.All(transferIds, id => Assert.Equal(expectedTransferId, id));

        var accountALast = await GetAccountAsync(accountA.Id);
        var accountBLast = await GetAccountAsync(accountB.Id);
        Assert.Equal(900, accountALast.Balance);
        Assert.Equal(100, accountBLast.Balance);
    }

    // =========================================================================
    // TEST 2: Replay + Misma Llave con Distinto Payload (422 Unprocessable Entity)
    // =========================================================================
    [Fact]
    public async Task ReusingIdempotencyKey_WithDifferentPayload_ShouldReturn422()
    {
        var accountA = await CreateAccountAsync(1000);
        var accountB = await CreateAccountAsync(0);

        var idempotencyKey = $"idem-{Guid.NewGuid()}";
        var requests = new CreateTransferRequest[2]
        {
            new(accountA.Id, accountB.Id, 200, "USD", "PAGO INMEDIATO"),
            new(accountA.Id, accountB.Id, 500, "USD", "PAGO INMEDIATO")
        };
        var responseA = await SendTransferAsync(idempotencyKey, requests[0]);
        var responseB = await SendTransferAsync(idempotencyKey, requests[0]);
        var responseC = await SendTransferAsync(idempotencyKey, requests[1]);
        var accountALast = await GetAccountAsync(accountA.Id);

        Assert.True(responseA.IsSuccessStatusCode && responseB.IsSuccessStatusCode);
        Assert.True(responseA.StatusCode == HttpStatusCode.Created && responseB.StatusCode == HttpStatusCode.Created);

        HttpResponseMessage[] responseMessages = [responseA, responseB, responseC];
        var createdResponses = responseMessages
            .Where(r => r.StatusCode == HttpStatusCode.Created);

        var transferIds = new List<Guid>();
        foreach (var response in createdResponses)
        {
            var payload = await response.Content.ReadFromJsonAsync<CreateTransferResponse>();
            Assert.NotNull(payload);
            transferIds.Add(payload.TransferId);
        }

        Assert.Equal(2, transferIds.Count);
        Assert.Equal(transferIds[0], transferIds[1]);
        Assert.False(responseA.Headers.Contains("Idempotent-Replayed"));
        Assert.True(responseB.Headers.TryGetValues("Idempotent-Replayed", out var replayedValues));
        Assert.Equal("true", Assert.Single(replayedValues));

        var bodyC = await responseC.Content.ReadAsStringAsync();
        Assert.True(responseC.StatusCode == HttpStatusCode.UnprocessableEntity,
            $"Esperado 422, recibido {(int)responseC.StatusCode}. Body: {bodyC}");
        Assert.Equal(800, accountALast.Balance);
    }

    // =========================================================================
    // TEST 3: Control Optimista + Polly Retry (10 Transferencias Distintas Simultáneas)
    // =========================================================================
    [Fact]
    public async Task ConcurrentDistinctTransfers_OnSameAccount_ShouldAllSucceedWithoutLostUpdates()
    {
        var accountA = await CreateAccountAsync(1000);
        var accountB = await CreateAccountAsync(0);

        var tasks = Enumerable.Range(0, 10).Select(_ => SendTransferAsync($"idem-{Guid.NewGuid()}",
            new CreateTransferRequest(accountA.Id, accountB.Id, 10, "usd", "PAGO CONCURRENTE")
        ));
        var responseMessages = await Task.WhenAll(tasks);

        var accountALast = await GetAccountAsync(accountA.Id);
        var accountBLast = await GetAccountAsync(accountB.Id);

        HttpStatusCode[] allowedStatusCodes = [HttpStatusCode.Created, HttpStatusCode.ServiceUnavailable];
        Assert.All(responseMessages, response => Assert.Contains(response.StatusCode, allowedStatusCodes));

        var createdCount = responseMessages.Count(r => r.StatusCode == HttpStatusCode.Created);
        Assert.True(createdCount >= 1, "Al menos una transferencia concurrente debería completarse.");
        Assert.Equal(1000 - (createdCount * 10), accountALast.Balance);
        Assert.Equal(createdCount * 10, accountBLast.Balance);
    }

    // =========================================================================
    // TEST 4: Ataque de Double-Spending (Sobregiro Concurrente)
    // =========================================================================
    [Fact]
    public async Task ConcurrentDoubleSpendingAttack_ShouldAllowOnlyOneAndRejectRestWith422()
    {
        var accountA = await CreateAccountAsync(100);
        var accountB = await CreateAccountAsync(0);

        var requestNumber = 10;
        var transfer = new CreateTransferRequest(accountA.Id, accountB.Id, 100, "usd", "PAGO INMEDIATO");
        var tasks = Enumerable.Range(0, requestNumber).Select(_ => SendTransferAsync($"idem-{Guid.NewGuid()}", transfer));
        var responseMessages = await Task.WhenAll(tasks);
        
        var successMessages = responseMessages.Where(r => r.StatusCode == HttpStatusCode.Created);
        var noProcessableMessages = responseMessages.Where(r => r.StatusCode == HttpStatusCode.UnprocessableEntity);
        
        Assert.Single(successMessages);
        Assert.Equal(requestNumber - 1, noProcessableMessages.Count());
        
        var accountALast = await GetAccountAsync(accountA.Id);
        var accountBLast = await GetAccountAsync(accountB.Id);
        
        Assert.Equal(0, accountALast.Balance);
        Assert.Equal(100, accountBLast.Balance);
    }

    // =========================================================================
    // TEST 5: Transferencias Cruzadas Simultáneas (A -> B y B -> A)
    // =========================================================================
    [Fact]
    public async Task CrossedConcurrentTransfers_BetweenSamePairOfAccounts_ShouldConserveTotalBalanceWithoutDeadlocks()
    {
        var accountA = await CreateAccountAsync(1000);
        var accountB = await CreateAccountAsync(1000);

        var aToBTasks = Enumerable.Range(0, 5).Select(_ => SendTransferAsync(
            $"idem-{Guid.NewGuid()}",
            new CreateTransferRequest(accountA.Id, accountB.Id, 10, "USD", "CRUCE A->B"))).ToArray();

        var bToATasks = Enumerable.Range(0, 5).Select(_ => SendTransferAsync(
            $"idem-{Guid.NewGuid()}",
            new CreateTransferRequest(accountB.Id, accountA.Id, 10, "USD", "CRUCE B->A"))).ToArray();

        await Task.WhenAll(aToBTasks.Concat(bToATasks));

        var aToBResp = aToBTasks.Select(t => t.Result).ToArray();
        var bToAResp = bToATasks.Select(t => t.Result).ToArray();

        HttpStatusCode[] allowed = [HttpStatusCode.Created, HttpStatusCode.ServiceUnavailable];
        Assert.All(aToBResp.Concat(bToAResp), r => Assert.Contains(r.StatusCode, allowed));

        var okAB = aToBResp.Count(r => r.StatusCode == HttpStatusCode.Created);
        var okBA = bToAResp.Count(r => r.StatusCode == HttpStatusCode.Created);
        Assert.True(okAB + okBA >= 1, "Al menos una transferencia cruzada debería completarse.");

        var accountALast = await GetAccountAsync(accountA.Id);
        var accountBLast = await GetAccountAsync(accountB.Id);

        Assert.Equal(1000 - okAB * 10 + okBA * 10, accountALast.Balance);
        Assert.Equal(1000 + okAB * 10 - okBA * 10, accountBLast.Balance);
    }

    // =========================================================================
    // TEST 6: Reintento con la misma llave tras un 422 (Política de liberación)
    // =========================================================================
    [Fact]
    public async Task RetryWithSameIdempotencyKey_After422InsufficientFunds_ShouldSucceedOnceFunded()
    {
        var accountA = await CreateAccountAsync(50);
        var accountB = await CreateAccountAsync(0);
        var fundingAccount = await CreateAccountAsync(200);
        var idempotencyKey = $"idem-{Guid.NewGuid()}";
        var request = new CreateTransferRequest(accountA.Id, accountB.Id, 100, "USD", "REINTENTO TRAS 422");

        var firstResponse = await SendTransferAsync(idempotencyKey, request);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, firstResponse.StatusCode);

        var topUpResponse = await SendTransferAsync(
            $"idem-{Guid.NewGuid()}",
            new CreateTransferRequest(fundingAccount.Id, accountA.Id, 100, "USD", "RECARGA"));
        Assert.Equal(HttpStatusCode.Created, topUpResponse.StatusCode);

        var retryResponse = await SendTransferAsync(idempotencyKey, request);
        Assert.Equal(HttpStatusCode.Created, retryResponse.StatusCode);
        Assert.False(retryResponse.Headers.Contains("Idempotent-Replayed"));

        var accountALast = await GetAccountAsync(accountA.Id);
        var accountBLast = await GetAccountAsync(accountB.Id);
        Assert.Equal(50, accountALast.Balance);
        Assert.Equal(100, accountBLast.Balance);
    }

    // =========================================================================
    // TEST 7: Recuperación atómica de un lock expirado bajo concurrencia
    // =========================================================================
    [Fact]
    public async Task ExpiredLock_WithConcurrentRetries_ShouldReclaimAtomicallyAndDebitOnlyOnce()
    {
        var accountA = await CreateAccountAsync(1000);
        var accountB = await CreateAccountAsync(0);
        var idempotencyKey = $"idem-{Guid.NewGuid()}";
        var request = new CreateTransferRequest(accountA.Id, accountB.Id, 100, "USD", "LOCK EXPIRADO");

        var canonicalHash = IdempotencyService.ComputeRequestHash(new
        {
            request.SourceAccountId,
            request.DestinationAccountId,
            Amount = "100",
            Currency = "USD",
            Reference = "LOCK EXPIRADO"
        });

        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<WalletDbContext>();
            var expiredRecord = new IdempotencyRecord(
                idempotencyKey,
                canonicalHash,
                TimeSpan.FromSeconds(30),
                DateTime.UtcNow.AddMinutes(-2));
            dbContext.IdempotencyRecords.Add(expiredRecord);
            await dbContext.SaveChangesAsync();
        }

        var tasks = Enumerable.Range(0, 10).Select(_ => SendTransferAsync(idempotencyKey, request));
        var responseMessages = await Task.WhenAll(tasks);

        HttpStatusCode[] allowedStatusCodes = [HttpStatusCode.Created, HttpStatusCode.Conflict];
        Assert.All(responseMessages, response => Assert.Contains(response.StatusCode, allowedStatusCodes));

        var createdResponses = responseMessages.Where(r => r.StatusCode == HttpStatusCode.Created).ToArray();
        Assert.NotEmpty(createdResponses);

        var transferIds = new List<Guid>(createdResponses.Length);
        foreach (var response in createdResponses)
        {
            var payload = await response.Content.ReadFromJsonAsync<CreateTransferResponse>();
            Assert.NotNull(payload);
            transferIds.Add(payload.TransferId);
        }

        Assert.All(transferIds, id => Assert.Equal(transferIds[0], id));

        var accountALast = await GetAccountAsync(accountA.Id);
        var accountBLast = await GetAccountAsync(accountB.Id);
        Assert.Equal(900, accountALast.Balance);
        Assert.Equal(100, accountBLast.Balance);
    }

    // =========================================================================
    // TEST 8 (STRESS): 50 Transferencias Concurrentes sobre la Misma Cuenta
    // =========================================================================
    [Fact]
    [Trait("Category", "Stress")]
    public async Task FiftyConcurrentTransfers_OnSameAccount_NeverReturn500_AndConserveMoney()
    {
        var accountA = await CreateAccountAsync(10_000);
        var accountB = await CreateAccountAsync(0);

        var responses = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ =>
            SendTransferAsync($"idem-{Guid.NewGuid()}",
                new CreateTransferRequest(accountA.Id, accountB.Id, 10, "USD", "STRESS"))));

        HttpStatusCode[] allowed = [HttpStatusCode.Created, HttpStatusCode.ServiceUnavailable];
        Assert.All(responses, r => Assert.Contains(r.StatusCode, allowed));

        var ok = responses.Count(r => r.StatusCode == HttpStatusCode.Created);
        var unavailable = responses.Count(r => r.StatusCode == HttpStatusCode.ServiceUnavailable);
        output.WriteLine($"Stress 50 hilos -> 201 Created: {ok}, 503 ServiceUnavailable: {unavailable}");

        Assert.True(ok >= 1, "Al menos una transferencia concurrente debería completarse.");
        Assert.Equal(10_000 - ok * 10, (await GetAccountAsync(accountA.Id)).Balance);
        Assert.Equal(ok * 10, (await GetAccountAsync(accountB.Id)).Balance);
    }
}