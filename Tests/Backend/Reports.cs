using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using LightJson;
using Unisave.Arango;
using Unisave.Arango.Query;
using Unisave.Contracts;
using Unisave.Foundation;
using Unisave.HttpClient;
using Unisave.SteamMicrotransactions.Steam;
using Unisave.SteamMicrotransactions.Steam.Steam;

// Offline only. The handler never forwards requests to the network.
internal sealed class Reports : HttpMessageHandler, IArango
{
    internal readonly List<string> Times = new List<string>();
    internal readonly List<JsonObject> Writes = new List<JsonObject>();
    internal readonly CancellationTokenSource Stop = new CancellationTokenSource();
    internal Func<int, JsonArray> Next;
    internal Action AfterWrite;
    internal int Limit = 8;
    internal static JsonObject Row(ulong order, string time, string status = "Succeeded")
    {
        return new JsonObject()
            .Add("orderid", order.ToString())
            .Add("transid", order.ToString())
            .Add("status", status)
            .Add("time", time);
    }

    internal static JsonArray Page(params JsonObject[] items)
    {
        var result = new JsonArray();
        foreach (var item in items) result.Add(item);
        return result;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
    {
        if (req.Method != HttpMethod.Get || !req.RequestUri.AbsolutePath.EndsWith("/GetReport/v5/"))
            throw new Exception("Unexpected request");
        string query = Uri.UnescapeDataString(req.RequestUri.Query);
        if (!query.Contains("maxresults=1000") || !query.Contains("type=GAMESALES"))
            throw new Exception("Wrong report parameters");
        Times.Add(query.Split(new[] { "time=" }, StringSplitOptions.None)[1].Split('&')[0]);
        if (Times.Count > Limit) throw new Exception("Report loop exceeded test request limit");
        var orders = Next(Times.Count);
        var body = new JsonObject().Add("response", new JsonObject()
            .Add("result", "OK")
            .Add("params", new JsonObject().Add("orders", orders).Add("count", orders.Count)));
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
            Content = new StringContent(body.ToString(), System.Text.Encoding.UTF8, "application/json")
        });
    }

    internal void Run()
    {
        var env = new EnvStore();
        env.Set("STEAM_API_URL", "https://steam.invalid/");
        env.Set("STEAM_MTX_RECONCILE_TRANSACTIONS_YOUNGER_THAN_DAYS", 36500);
        env.Set("STEAM_APP_ID", "0");
        env.Set("STEAM_PUBLISHER_KEY", "fixture");
        var config = SteamMicrotransactionsConfig.ParseFromEnv(env);
        using (var http = new HttpClient(this, false))
        {
            var api = new SteamWebMtxApi(new Client(new Factory(http)), config);
            new ProcessSteamReportJob(config, api, this).RunAsync(Stop.Token).GetAwaiter().GetResult();
        }
    }

    public List<JsonValue> ExecuteRawAqlQuery(string query, JsonObject parameters)
    {
        if (!query.Contains("FILTER entity.OrderId == order.orderid") ||
            !query.Contains("SteamReportOrder: order") || !query.Contains("SteamReportOrderTimestamp: @now"))
            throw new Exception("Unexpected report write");
        Writes.Add(parameters);
        AfterWrite?.Invoke();
        return new List<JsonValue>();
    }

    public List<JsonValue> ExecuteAqlQuery(AqlQuery query) => throw new NotSupportedException();
    public void CreateCollection(string n, CollectionType t) => throw new NotSupportedException();
    public void DeleteCollection(string n) => throw new NotSupportedException();
    public void CreateIndex(string n, string t, string[] fields, JsonObject opts) => throw new NotSupportedException();
}
