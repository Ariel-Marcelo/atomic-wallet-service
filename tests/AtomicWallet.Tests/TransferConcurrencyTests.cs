using System.Net;
using System.Net.Http.Json;
using AtomicWallet.Api.Features.Accounts;
using AtomicWallet.Api.Features.Transfers.CreateTransfer;
using Microsoft.AspNetCore.Mvc.Testing;


namespace AtomicWallet.Tests;

public class TransferConcurrencyTests(WebApplicationFactory<Program> factory)
    : IClassFixture<WebApplicationFactory<Program>>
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

        Assert.All(responseMessages, response => Assert.True(response.StatusCode == HttpStatusCode.Created));
        Assert.Equal(900, accountALast.Balance);
        Assert.Equal(100, accountBLast.Balance);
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

        var aToB = Enumerable.Range(0, 5).Select(_ => SendTransferAsync(
            $"idem-{Guid.NewGuid()}",
            new CreateTransferRequest(accountA.Id, accountB.Id, 10, "USD", "CRUCE A->B")));

        var bToA = Enumerable.Range(0, 5).Select(_ => SendTransferAsync(
            $"idem-{Guid.NewGuid()}",
            new CreateTransferRequest(accountB.Id, accountA.Id, 10, "USD", "CRUCE B->A")));

        var responseMessages = await Task.WhenAll(aToB.Concat(bToA));

        Assert.All(responseMessages, response => Assert.Equal(HttpStatusCode.Created, response.StatusCode));

        var accountALast = await GetAccountAsync(accountA.Id);
        var accountBLast = await GetAccountAsync(accountB.Id);

        Assert.Equal(1000, accountALast.Balance);
        Assert.Equal(1000, accountBLast.Balance);
    }
}