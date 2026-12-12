using System.ComponentModel.DataAnnotations;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using PortfolioManager.Api.Controllers;
using PortfolioManager.Api.Data;
using PortfolioManager.Api.Dtos;
using PortfolioManager.Api.Models;
using PortfolioManager.Api.Fipiran;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;

void Check(bool pass, string message) { if (!pass) throw new Exception(message); Console.WriteLine("PASS " + message); }

if (args.Contains("--inspect"))
{
    using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite("Data Source=portfolio.db;Mode=ReadOnly").Options);
    foreach (var a in db.Assets.AsNoTracking().Where(a=>a.Type=="ETF" || a.Type=="Fund").ToList()
        .Where(a=>a.PriceVolatilityRisk!="low" || a.Name.Contains("ثابت")))
        Console.WriteLine($"{a.Identifier} | {a.TsetmcInsCode} | {a.Symbol} | {a.Name} | {a.PriceVolatilityRisk}");
    return;
}

if (args.Contains("--apply") || args.Contains("--apply-repair"))
{
    var path = Path.GetFullPath("portfolio.db");
    var backupPath = Path.GetFullPath(args.Contains("--apply-repair")
        ? "tests/AssetRiskChecks/obj/portfolio-before-fixed-income-repair.db"
        : "tests/AssetRiskChecks/obj/portfolio-before-risk.db");
    if (File.Exists(backupPath)) throw new Exception("Backup already exists; refusing to overwrite it.");
    using (var source = new SqliteConnection($"Data Source={path};Mode=ReadOnly"))
    using (var backup = new SqliteConnection($"Data Source={backupPath}"))
    { source.Open(); backup.Open(); source.BackupDatabase(backup); }
    using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={path}").Options);
    var before = (db.Assets.Count(), db.Prices.Count(), db.DerivativeContracts.Count());
    db.Database.Migrate();
    Check(before == (db.Assets.Count(), db.Prices.Count(), db.DerivativeContracts.Count()), "local assets, prices and contracts preserved");
    var assets = db.Assets.AsNoTracking().ToList();
    Check(assets.All(a => a.PriceVolatilityRisk == AssetPriceVolatilityRisk.Classify(a)), "every stored category matches classifier");
    foreach (var group in assets.GroupBy(a=>a.PriceVolatilityRisk)) Console.WriteLine($"{group.Key}: {group.Count()}");
    Check(assets.Single(a=>a.Symbol=="عیار").PriceVolatilityRisk=="high", "Ayar is high");
    Console.WriteLine("Backup: " + backupPath);
    return;
}

using var connection = new SqliteConnection("Data Source=:memory:"); connection.Open();
var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
using var context = new AppDbContext(options);
var migrator = context.GetService<IMigrator>();
await migrator.MigrateAsync("20261101152136_AddFeeRates");
var catalog = System.Text.Json.JsonDocument.Parse(File.ReadAllText("Data/AssetRiskFundCatalog.json"));
var lowFund = catalog.RootElement.EnumerateArray().First(f=>f.GetProperty("risk").GetString()=="low" && f.GetProperty("insCode").GetString()!="");
using(var cmd=connection.CreateCommand()) {
cmd.CommandText="""
INSERT INTO Assets (Symbol,Identifier,Name,Type,CreatedAt,TsetmcInsCode) VALUES
('gold','gold','طلا','Gold','2026-01-01',NULL),
('leveraged','leveraged','صندوق اهرمی','ETF','2026-01-01',NULL),
('mixed','mixed','صندوق مختلط','ETF','2026-01-01',NULL),
('opaque','opaque','opaque','ETF','2026-01-01',$code),
('unknown','unknown','unknown','Other','2026-01-01',NULL);
INSERT INTO Prices(AssetId,Value,Date) VALUES(1,'100','2026-01-01');
""";
cmd.Parameters.AddWithValue("$code",lowFund.GetProperty("insCode").GetString()); cmd.ExecuteNonQuery();
}
await migrator.MigrateAsync("20261120111616_AddAssetPriceVolatilityRisk");
context.Database.ExecuteSqlRaw("""
    UPDATE Assets SET PriceVolatilityRisk='high', Name='صندوق درآمد ثابت' WHERE Symbol='mixed';
    UPDATE Assets SET PriceVolatilityRisk='high' WHERE Symbol='opaque';
    """);
await context.Database.MigrateAsync();
Check(context.Assets.Single(a=>a.Symbol=="mixed").PriceVolatilityRisk=="low", "repair migration corrects previously high fixed-income name");
Check(context.Assets.Single(a=>a.Symbol=="opaque").PriceVolatilityRisk=="low", "migration uses fund metadata rather than ambiguous name");
Check(context.Assets.Single(a=>a.Symbol=="leveraged").PriceVolatilityRisk=="very_high", "migration classifies leveraged units");
Check(context.Prices.Count()==1 && context.Assets.Count()==5,"migration preserves existing prices and assets");
Check(context.Assets.Single(a=>a.Symbol=="unknown").PriceVolatilityRisk=="unassessed", "unknown type is not guessed");
var staleFund = catalog.RootElement.EnumerateArray().First(f=>f.GetProperty("risk").GetString()=="high");
Check(AssetPriceVolatilityRisk.Classify(new Asset {Type="ETF",Name="صندوق درآمد ثابت", Identifier=staleFund.GetProperty("identifier").GetString()!})=="low", "fixed-income name overrides stale catalog category");
Check(AssetPriceVolatilityRisk.Classify(new Asset {Type="ETF",Name="صندوق سهامی اهرمی", Identifier="new-leveraged"})=="very_high", "fixed-income correction leaves leveraged funds very high");
var controller = new AssetsController(context);
await controller.Create(new AssetRequest("stock","stock","stock","Stock"));
Check(context.Assets.Single(a=>a.Symbol=="STOCK").PriceVolatilityRisk=="high", "old API requests infer category");
var imported = new Asset {Symbol="BTC", Identifier="BTC",Name="Bitcoin",Type="Crypto"};
context.Assets.Add(imported); await context.SaveChangesAsync();
Check(imported.PriceVolatilityRisk=="very_high", "background imports automatically classified");
var manual=new Asset {Symbol="manual",Identifier="manual",Name="manual",Type="Stock",PriceVolatilityRisk="unassessed"};
context.Assets.Add(manual); context.SaveChanges();
Check(manual.PriceVolatilityRisk=="unassessed", "explicit unassessed category preserved");
await controller.Update(imported.Id,new AssetRequest("BTC","BTC","Bitcoin","Crypto","medium"));
await controller.Update(imported.Id,new AssetRequest("BTC","BTC","Bitcoin","Crypto"));
Check(imported.PriceVolatilityRisk=="medium", "manual override survives old-client update");
var projected=await context.Assets.Where(a=>a.Id==imported.Id).Select(AssetDtoMapping.Projection).SingleAsync();
Check(projected.PriceVolatilityRisk=="medium", "API projection includes risk");
// ASP.NET validates positional records using constructor-parameter metadata.
var riskParameter = typeof(AssetRequest).GetConstructors().Single(c=>c.IsPublic).GetParameters().Single(p=>p.Name=="PriceVolatilityRisk");
var riskValidation = riskParameter.GetCustomAttributes(typeof(RegularExpressionAttribute),false).Cast<RegularExpressionAttribute>().Single();
Check(!riskValidation.IsValid("bogus") && !riskValidation.IsValid("high\n") && riskValidation.IsValid("high") && riskValidation.IsValid(null), "API validates supported categories and allows old requests");
try { context.Database.ExecuteSqlRaw("UPDATE Assets SET PriceVolatilityRisk='bogus'"); throw new Exception("Constraint failed"); }
catch(SqliteException) { Console.WriteLine("PASS database rejects unsupported category"); }

// Reproduce a live source receiving fixed-income metadata for assets already marked high.
var sourceRegNo = lowFund.GetProperty("identifier").GetString()!["FUND-".Length..];
var sourceCode = lowFund.GetProperty("insCode").GetString()!;
context.Database.ExecuteSqlRaw("UPDATE Assets SET PriceVolatilityRisk='high' WHERE Symbol='opaque'");
context.Database.ExecuteSqlInterpolated($"UPDATE Assets SET Type='Fund',Identifier={"FUND-"+sourceRegNo},PriceVolatilityRisk='high' WHERE Symbol='unknown'");
var sourceJson = System.Text.Json.JsonSerializer.Serialize(new { items = new[] { new {
    regNo=sourceRegNo, name="درآمد ثابت آزمایشی", fundType=4, typeOfInvest="IssuanceAndCancellation",
    cancelNav=100m, issueNav=100m, date=DateTime.UtcNow.Date, insCode=sourceCode
} } });
var services = new ServiceCollection();
services.AddDbContext<AppDbContext>(o=>o.UseSqlite(connection));
services.AddSingleton(new FipiranClient(new HttpClient(new FundResponse(sourceJson)) {BaseAddress=new Uri("https://example.test/")}));
using(var provider=services.BuildServiceProvider())
using(var service=new FipiranPriceSyncService(provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(new FipiranOptions()), NullLogger<FipiranPriceSyncService>.Instance))
{
    var sync=typeof(FipiranPriceSyncService).GetMethod("SyncPricesAsync",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)!;
    await (Task)sync.Invoke(service,[new FipiranOptions(),CancellationToken.None])!;
}
context.ChangeTracker.Clear();
Check(context.Assets.Single(a=>a.Symbol=="opaque").PriceVolatilityRisk=="low", "live metadata repairs existing high ETF");
Check(context.Assets.Single(a=>a.Identifier=="FUND-"+sourceRegNo).PriceVolatilityRisk=="low", "live metadata repairs existing high redemption fund");
Check(context.Assets.Single(a=>a.Identifier=="BTC").PriceVolatilityRisk=="medium", "fixed-income sync preserves other risk categories");
var preservedPrices = context.Prices.Count();
await migrator.MigrateAsync("20261101152136_AddFeeRates");
await migrator.MigrateAsync();
Check(context.Prices.Count()==preservedPrices && context.Assets.Count()==8,"rollback and reapply preserve assets and prices");
Check(!context.Database.HasPendingModelChanges(),"migration snapshot matches model");

sealed class FundResponse(string json) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) {
            Content=new StringContent(json,System.Text.Encoding.UTF8,"application/json") });
}
