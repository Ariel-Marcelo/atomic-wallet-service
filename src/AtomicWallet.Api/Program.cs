using AtomicWallet.Api.Common.Idempotency;
using AtomicWallet.Api.Common.Persistence;
using AtomicWallet.Api.Features.Transfers.CreateTransfer;
using AtomicWallet.Api.Features.Accounts;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<WalletDbContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("WalletDb")));

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<IdempotencyService>();
builder.Services.AddScoped<CreateTransferHandler>();

var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { Status = "Healthy" }));

app.MapAccountEndpoints();
app.MapTransferEndpoints();

app.Run();

public partial class Program;