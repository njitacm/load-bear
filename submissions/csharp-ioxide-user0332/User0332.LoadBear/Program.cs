using System.Net;
using GenHTTP.Engine.Ioxide;
using Microsoft.Extensions.Logging;
using User0332.LoadBear;

var databasePath = Environment.GetEnvironmentVariable("SQLITE_PATH")
	?? throw new InvalidOperationException("SQLITE_PATH is required");
var tokenSecret = Environment.GetEnvironmentVariable("TOKEN_SECRET")
	?? throw new InvalidOperationException("TOKEN_SECRET is required");
var host = Environment.GetEnvironmentVariable("HOST") ?? "127.0.0.1";
var port = int.Parse(Environment.GetEnvironmentVariable("PORT") ?? "3000");

SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3());

var database = new EventDatabase(databasePath);
database.Initialize();

var handler = new ApiHandler(database, tokenSecret);
using var loggerFactory = LoggerFactory.Create(logging => logging.AddConsole());
Console.WriteLine($"listening on {host}:{port}");

await Host.Create()
	.Handler(handler)
	.Logging(loggerFactory, logRequests: false)
	.Bind(IPAddress.Parse(host), (ushort)port, dualStack: false)
	.RunAsync();
