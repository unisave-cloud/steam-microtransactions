using System;
using System.Globalization;
using LightJson;
using Unisave.Arango.Expressions;
using Unisave.Serialization;
using Unisave.Serialization.Context;
using Unisave.SteamMicrotransactions.Steam;
using static Reports;

// Run as a console program outside Assets so tests never enter a game upload.
internal static class SteamBackendTests
{
    private const string T = "2026-03-29T00:59:59Z";
    private const string U = "2026-03-29T01:00:00Z";
    private static int passed;

    private static void Check(bool success, string scenario)
    {
        if (!success)
            throw new Exception(scenario);
        Console.WriteLine("OK " + scenario);
        passed++;
    }

    private static Reports Run(params JsonArray[] pages)
    {
        var reports = new Reports {
            Next = n => n <= pages.Length ? pages[n - 1] : Page()
        };
        reports.Run();
        return reports;
    }

    private static void CheckPagination()
    {
        var empty = Run();
        Check(empty.Times.Count == 1 && empty.Writes.Count == 0, "Empty report");

        var a = Row(1, T);
        var b = Row(2, T);
        var c = Row(3, T);
        var d = Row(4, U);
        var repeat = Run(Page(a, b), Page(a, b));
        Check(repeat.Times.Count == 2 && repeat.Writes.Count == 1 &&
            repeat.Writes[0]["orders"].AsJsonArray.Count == 2, "Repeated boundary page");

        var shuffled = Run(Page(a, b), Page(b, a));
        Check(shuffled.Writes.Count == 1 && shuffled.Times.Count == 2,
            "Same rows in a different order");

        var more = Run(Page(a, b), Page(b, c), Page(c, d), Page(d));
        Check(more.Times.Count == 4 && more.Times[1] == T &&
            more.Times[2] == T && more.Times[3] == U &&
            more.Writes.Count == 3 && more.Writes[1]["orders"].AsJsonArray.Count == 1 &&
            more.Writes[1]["orders"][0]["orderid"].AsString == "3",
            "Overlapping pages with a different order in the same second");

        var changed = Run(Page(a, b), Page(a, Row(2, T, "Refunded")));
        Check(changed.Writes.Count == 2 && changed.Writes[1]["orders"].AsJsonArray.Count == 1 &&
            changed.Writes[1]["orders"][0]["status"].AsString == "Refunded",
            "Same-second status change");

        var item = Row(1, T).Add("items", Page(new JsonObject()
            .Add("itemid", "1").Add("itemstatus", "Refunded")));
        var items = Run(Page(a), Page(item));
        Check(items.Writes.Count == 2 &&
            items.Writes[1]["orders"][0]["items"][0]["itemstatus"].AsString == "Refunded",
            "Same-second item change");

        var one = Run(Page(a), Page(d), Page(d));
        Check(one.Times.Count == 3 && one.Writes.Count == 2, "Short page followed by more sales");

        var unsorted = Run(Page(d, a), Page(d));
        Check(unsorted.Times[1] == U && unsorted.Writes.Count == 1,
            "Maximum UTC timestamp even on unsorted pages");

        var stale = Run(Page(d), Page(a, b));
        Check(stale.Times.Count == 2 && stale.Writes.Count == 1, "No cursor regression");

        var overlap = Run(Page(a, b), Page(b, c), Page(a, b));
        Check(overlap.Times.Count == 3 && overlap.Writes.Count == 2,
            "Cycle back to an earlier page");

        var changing = new Reports { Next = n => Page(Row((ulong)n + 10, T), b) };
        changing.Run();
        Check(changing.Times.Count == 4 && changing.Writes.Count == 4,
            "Bounded changing pages at one timestamp");

        var page = new JsonArray();
        for (ulong i = 1; i <= 1000; i++)
            page.Add(Row(i, T));
        var full = Run(page, page);
        Check(full.Writes.Count == 1 && full.Times.Count == 2 &&
            full.Writes[0]["orders"].AsJsonArray.Count == 1000, "Repeated full page");
    }

    private static void CheckCalendar()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("th-TH");
            var result = Run(Page(Row(1, T)), Page(Row(2, U)));
            Check(result.Times[1] == T && result.Times[2] == U &&
                result.Times[0].EndsWith("Z", StringComparison.Ordinal),
                "Report times use UTC and the Gregorian calendar");
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    private static void CheckCancellation()
    {
        for (int step = 0; step < 3; step++)
        {
            var reports = new Reports();
            reports.Next = n => {
                if (step == 1)
                    reports.Stop.Cancel();
                return Page(Row(1, T), Row(2, T));
            };
            if (step == 0)
                reports.Stop.Cancel();
            if (step == 2)
                reports.AfterWrite = reports.Stop.Cancel;
            try
            {
                reports.Run();
                throw new Exception("Cancellation ignored");
            }
            catch (OperationCanceledException)
            {
                Check(reports.Times.Count == (step == 0 ? 0 : 1) &&
                    reports.Writes.Count == (step == 2 ? 1 : 0), "Cancellation step " + step);
            }
        }
    }

    private static void CheckStorage()
    {
        foreach (string spelling in new[] { "auhorized", "authorized" })
        {
            var raw = new JsonObject().Add("State", spelling).Add("StateBeforeException", spelling);
            var order = Serializer.FromJson<SteamTransactionEntity>(
                raw, DeserializationContext.ServerStorageToServer
            );
            Check(order.State == "authorized" && order.StateBeforeException == "authorized" &&
                SteamTransactionState.IsAuthorized(spelling), "Reading " + spelling);

            var unchanged = Serializer.ToJson(order, SerializationContext.ServerToServerStorage);
            Check(unchanged["State"].AsString == spelling &&
                unchanged["StateBeforeException"].AsString == spelling,
                "Preserve stored spelling on unrelated save");

            order.StateBeforeException = order.State;
            order.State = SteamTransactionState.Exception;
            var stored = Serializer.ToJson(order, SerializationContext.ServerToServerStorage);
            Check(stored["State"].AsString == "exception" &&
                stored["StateBeforeException"].AsString == "authorized",
                "New exception after " + spelling);
        }

        var tx = new SteamTransactionEntity { State = SteamTransactionState.Authorized };
        var json = Serializer.ToJson(tx, SerializationContext.ServerToServerStorage);
        Check(json["State"].AsString == "authorized" && json["StateBeforeException"].IsNull &&
            !json.AsJsonObject.ContainsKey("state") && !json.AsJsonObject.ContainsKey("stateBeforeException"),
            "New writes keep the document keys");
        Check(!SteamTransactionState.IsAuthorized(null) &&
            !SteamTransactionState.IsAuthorized(SteamTransactionState.Initiated) &&
            !SteamTransactionState.IsAuthorized(SteamTransactionState.Completed),
            "Do not classify unrelated states as authorized");

        var failed = Serializer.FromJson<SteamTransactionEntity>(
            new JsonObject().Add("State", "exception").Add("StateBeforeException", "auhorized"),
            DeserializationContext.ServerStorageToServer
        );
        Check(failed.State == "exception" && failed.StateBeforeException == "authorized",
            "A historical authorization does not change the current state");

        var parser = new LinqToAqlExpressionParser();
        string aql = parser.ParseEntity<SteamTransactionEntity>(t =>
            t.State == SteamTransactionState.Authorized ||
            t.State == SteamTransactionState.LegacyAuthorized
        ).ToAql();
        Check(aql.Contains("State") && aql.Contains("authorized") && aql.Contains("auhorized"),
            "Unisave converts the compatibility filter to AQL");
    }

    private static void Main()
    {
        CheckStorage();
        CheckPagination();
        CheckCalendar();
        CheckCancellation();
        Console.WriteLine("Passed " + passed + " offline checks");
    }
}
