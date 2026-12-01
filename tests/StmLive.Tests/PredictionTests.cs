using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using StmLive.Core;
using StmLive.Core.Db;
using StmLive.Core.Prediction;

namespace StmLive.Tests;

[Collection("db")]
public sealed class PredictionTests(PostgisFixture fx)
{
    /// <summary>Monday 2026-11-02 08:00 Montréal (EST) = 13:00 UTC.</summary>
    private static readonly DateTimeOffset Start = new(2026, 11, 2, 13, 0, 0, TimeSpan.Zero);

    private static async Task SeedAsync(NpgsqlDataSource db, int days, Func<int, int, int> delay, int perHour = 6)
    {
        var m = new Maintenance(db, NullLogger<Maintenance>.Instance);
        for (var d = 0; d <= days; d += 3) await m.EnsurePartitionsAsync(Start.AddDays(d), daysAhead: 4);
        await using var conn = await db.OpenConnectionAsync();
        await using var w = await conn.BeginBinaryImportAsync(
            "copy stop_delays (scheduled_at, trip_id, start_date, route_id, stop_id, stop_sequence, observed_at, delay_s) from stdin (format binary)");
        var rnd = new Random(7);
        for (var d = 0; d < days; d++)
            for (var h = 0; h < 12; h++)
                for (var k = 0; k < perHour; k++)
                {
                    var sched = Start.AddDays(d).AddHours(h).AddMinutes(k * 10);
                    var stop = k % 2 == 0 ? "S1" : "S2";
                    var dl = delay(h, k) + rnd.Next(-20, 21);
                    await w.StartRowAsync();
                    await w.WriteAsync(sched.UtcDateTime, NpgsqlTypes.NpgsqlDbType.TimestampTz);
                    await w.WriteAsync($"T{d}_{h}_{k}", NpgsqlTypes.NpgsqlDbType.Text);
                    await w.WriteAsync(DateOnly.FromDateTime(sched.UtcDateTime), NpgsqlTypes.NpgsqlDbType.Date);
                    await w.WriteAsync("R1", NpgsqlTypes.NpgsqlDbType.Text);
                    await w.WriteAsync(stop, NpgsqlTypes.NpgsqlDbType.Text);
                    await w.WriteAsync(k + 1, NpgsqlTypes.NpgsqlDbType.Integer);
                    await w.WriteAsync(sched.AddSeconds(dl).UtcDateTime, NpgsqlTypes.NpgsqlDbType.TimestampTz);
                    await w.WriteAsync(dl, NpgsqlTypes.NpgsqlDbType.Integer);
                }
        await w.CompleteAsync();
    }

    [Fact]
    public async Task Baseline_is_the_median_for_route_stop_hour_and_day_type()
    {
        await using var db = await fx.NewDatabaseAsync();
        await SeedAsync(db, days: 5, delay: (h, _) => h == 0 ? 120 : 0); // 08:00 local runs 2 min late
        var p = await new DelayPredictor(db).PredictAsync("R1", "S1", new DateOnly(2026, 11, 9), new TimeOnly(8, 15));
        p.Method.ShouldBe("baseline");
        p.ExpectedS!.Value.ShouldBeInRange(90, 150);
        p.N.ShouldBe(15); // 5 weekdays x 3 arrivals at S1 in the 08:00 hour
        p.OnTimeProbability!.Value.ShouldBe(1.0);

        var none = await new DelayPredictor(db).PredictAsync("R1", "S1", new DateOnly(2026, 11, 8), new TimeOnly(8, 15)); // Sunday: no data
        none.Method.ShouldBe("none");
        none.Evaluation!.Summary.ShouldContain("No model yet");
    }

    [Fact]
    public async Task Trainer_waits_for_two_weeks_then_trains_and_compares_with_the_baseline()
    {
        await using var db = await fx.NewDatabaseAsync();
        await SeedAsync(db, days: 5, delay: (_, _) => 0);
        var early = await new ModelTrainer(db, NullLogger<ModelTrainer>.Instance).TrainAsync(DateTimeOffset.UtcNow);
        early.MaeModel.ShouldBeNull();
        early.Summary.ShouldContain("training starts at 14 days");

        await using var db2 = await fx.NewDatabaseAsync();
        // Delay grows through the day and differs by stop: learnable, and FastTree must run on this machine (arm64 included).
        await SeedAsync(db2, days: 16, delay: (h, k) => h * 25 + (k % 2) * 40, perHour: 12);
        var eval = await new ModelTrainer(db2, NullLogger<ModelTrainer>.Instance).TrainAsync(DateTimeOffset.UtcNow);
        eval.MaeModel.ShouldNotBeNull();
        eval.MaeBaseline.ShouldNotBeNull();
        eval.HoldoutRows!.Value.ShouldBeGreaterThan(100);
        eval.MaeModel!.Value.ShouldBeLessThan(40); // noise is +-20 s, so a working model lands near 10 s

        var p = await new DelayPredictor(db2).PredictAsync("R1", "S1", new DateOnly(2026, 11, 16), new TimeOnly(10, 0));
        p.Method.ShouldBe(eval.BeatsBaseline ? "model" : "baseline");
        p.Evaluation!.MaeModel.ShouldBe(eval.MaeModel);
    }

    [Fact]
    public async Task Heatmap_merges_hourly_histograms_into_medians()
    {
        await using var db = await fx.NewDatabaseAsync();
        await SeedAsync(db, days: 3, delay: (h, _) => h * 60);
        (await new Maintenance(db, NullLogger<Maintenance>.Instance).AggregateAsync(Start.AddDays(4))).ShouldBeGreaterThan(0);
        var cells = await new Queries(db).HeatmapAsync(new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 4), null, "weekday");
        var eight = cells.Single(c => c.Key == "R1" && c.Hour == 8);
        eight.N.ShouldBe(18);
        eight.MedianS!.Value.ShouldBeInRange(-30, 30);
        cells.Single(c => c.Key == "R1" && c.Hour == 13).MedianS!.Value.ShouldBeInRange(270, 330); // 5 h later: +5 min
    }
}
