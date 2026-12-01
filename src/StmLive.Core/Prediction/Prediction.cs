using Dapper;
using Microsoft.Extensions.Logging;
using Microsoft.ML;
using Microsoft.ML.Data;
using Npgsql;
using StmLive.Core.Delay;

namespace StmLive.Core.Prediction;

/// <summary>One observed stop arrival as the model sees it. Same shape at training and prediction time.</summary>
public sealed class DelayRow
{
    public string Route { get; set; } = "";
    public string DayType { get; set; } = "";   // weekday | saturday | sunday
    public float Hour { get; set; }
    public float StopSequence { get; set; }
    public float RouteHourMedian { get; set; }   // baseline: route x hour x day type
    public float StopBaseline { get; set; }      // baseline: route x stop x hour x day type (falls back to route level)
    public float Label { get; set; }             // delay in seconds
}

public sealed class DelayScore
{
    [ColumnName("Score")] public float Score { get; set; }
}

public sealed record PredictionDto(string Method, double? ExpectedS, double? P10S, double? P90S, double? OnTimeProbability, long N,
    string Explanation, EvaluationDto? Evaluation);

public sealed record EvaluationDto(DateTimeOffset? TrainedAt, DateTimeOffset? HoldoutFrom, DateTimeOffset? HoldoutTo, int? TrainRows, int? HoldoutRows,
    double? MaeModel, double? MaeBaseline, bool BeatsBaseline, double DataDays, int MinDataDays, string Summary);

public static class DayTypes
{
    public static string Of(DateOnly d) => d.DayOfWeek switch { DayOfWeek.Saturday => "saturday", DayOfWeek.Sunday => "sunday", _ => "weekday" };

    /// <summary>SQL for the Montréal-local day type of <c>scheduled_at</c>.</summary>
    public const string Sql = """
        case extract(isodow from scheduled_at at time zone 'America/Montreal') when 6 then 'saturday' when 7 then 'sunday' else 'weekday' end
        """;
}

/// <summary>
/// Trains the FastTree model nightly on everything except the most recent week, evaluates it on that week
/// against the baseline (historical median for route x stop x hour x day type), and stores both errors.
/// The model is only used if it beats the baseline.
/// </summary>
public sealed class ModelTrainer(NpgsqlDataSource db, ILogger<ModelTrainer> logger)
{
    public const int MinDataDays = 14;
    public const int HoldoutDays = 7;
    public const int MaxTrainRows = 300_000;
    public const int MaxHoldoutRows = 100_000;

    public async Task<EvaluationDto> TrainAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        await using var c = await db.OpenConnectionAsync(ct);
        var span = await c.QueryFirstAsync<(DateTime? Min, DateTime? Max)>("select min(scheduled_at), max(scheduled_at) from stop_delays");
        var days = span.Min is { } mn && span.Max is { } mx ? (mx - mn).TotalDays : 0;
        if (days < MinDataDays)
        {
            var msg = $"Only {days:0.0} days of history; training starts at {MinDataDays} days (one week to learn from, one to test on).";
            logger.LogInformation("{Message}", msg);
            return new EvaluationDto(null, null, null, null, null, null, null, false, days, MinDataDays, msg);
        }
        var holdoutTo = new DateTimeOffset(DateTime.SpecifyKind(span.Max!.Value, DateTimeKind.Utc));
        var holdoutFrom = holdoutTo.AddDays(-HoldoutDays);

        // Baselines from the training window only, so the hold-out week is never seen.
        await c.ExecuteAsync($"""
            create temp table b_stop as
              select route_id, stop_id, extract(hour from scheduled_at at time zone 'America/Montreal')::int as hour, {DayTypes.Sql} as day_type,
                     percentile_cont(0.5) within group (order by delay_s) as med, count(*) as n
              from stop_delays where scheduled_at < @hf group by 1, 2, 3, 4;
            create temp table b_route as
              select route_id, extract(hour from scheduled_at at time zone 'America/Montreal')::int as hour, {DayTypes.Sql} as day_type,
                     percentile_cont(0.5) within group (order by delay_s) as med
              from stop_delays where scheduled_at < @hf group by 1, 2, 3;
            """, new { hf = holdoutFrom.UtcDateTime });

        var train = await RowsAsync(c, "d.scheduled_at < @hf", MaxTrainRows, holdoutFrom, holdoutTo);
        var test = await RowsAsync(c, "d.scheduled_at >= @hf and d.scheduled_at <= @ht", MaxHoldoutRows, holdoutFrom, holdoutTo);
        if (train.Count < 1000 || test.Count < 100)
            return new EvaluationDto(null, holdoutFrom, holdoutTo, train.Count, test.Count, null, null, false, days, MinDataDays, "Not enough rows to train and test.");

        var ml = new MLContext(seed: 42);
        var pipeline = ml.Transforms.Categorical.OneHotHashEncoding("RouteEnc", nameof(DelayRow.Route), numberOfBits: 10)
            .Append(ml.Transforms.Categorical.OneHotEncoding("DayTypeEnc", nameof(DelayRow.DayType)))
            .Append(ml.Transforms.Concatenate("Features", "RouteEnc", "DayTypeEnc", nameof(DelayRow.Hour), nameof(DelayRow.StopSequence),
                nameof(DelayRow.RouteHourMedian), nameof(DelayRow.StopBaseline)))
            .Append(ml.Regression.Trainers.FastTree(labelColumnName: nameof(DelayRow.Label), numberOfLeaves: 31, numberOfTrees: 150,
                minimumExampleCountPerLeaf: 50, learningRate: 0.1));
        var model = pipeline.Fit(ml.Data.LoadFromEnumerable(train));

        var scored = ml.Data.CreateEnumerable<DelayScore>(model.Transform(ml.Data.LoadFromEnumerable(test)), reuseRowObject: false).ToList();
        var residuals = test.Zip(scored, (r, s) => r.Label - s.Score).ToArray();
        var maeModel = residuals.Average(Math.Abs);
        var maeBaseline = test.Average(r => Math.Abs(r.Label - r.StopBaseline));
        Array.Sort(residuals);
        var p10 = residuals[(int)(0.1 * (residuals.Length - 1))];
        var p90 = residuals[(int)(0.9 * (residuals.Length - 1))];
        var beats = maeModel < maeBaseline;

        using var ms = new MemoryStream();
        ml.Model.Save(model, ml.Data.LoadFromEnumerable(train).Schema, ms);
        await using var tx = await c.BeginTransactionAsync(ct);
        if (beats) await c.ExecuteAsync("update models set active = false where active", transaction: tx);
        await c.ExecuteAsync("""
            insert into models (kind, train_from, holdout_from, holdout_to, train_rows, holdout_rows, mae_model, mae_baseline,
                                residual_p10, residual_p90, beats_baseline, active, notes, data)
            values ('fasttree', @tf, @hf, @ht, @tr, @hr, @mm, @mb, @p10, @p90, @beats, @beats, @notes, @data)
            """, new
        {
            tf = span.Min!.Value, hf = holdoutFrom.UtcDateTime, ht = holdoutTo.UtcDateTime, tr = train.Count, hr = test.Count,
            mm = maeModel, mb = maeBaseline, p10 = (double)p10, p90 = (double)p90, beats,
            notes = beats ? "Model beats the baseline on the hold-out week." : "Model does not beat the baseline; the baseline is served.",
            data = ms.ToArray(),
        }, tx);
        await tx.CommitAsync(ct);
        logger.LogInformation("Model trained: MAE {Model:0.0}s vs baseline {Baseline:0.0}s on {Rows} hold-out arrivals", maeModel, maeBaseline, test.Count);
        return new EvaluationDto(now, holdoutFrom, holdoutTo, train.Count, test.Count, maeModel, maeBaseline, beats, days, MinDataDays,
            beats ? "Model beats the baseline." : "Model does not beat the baseline, so predictions use the baseline.");
    }

    private static async Task<List<DelayRow>> RowsAsync(NpgsqlConnection c, string where, int limit, DateTimeOffset hf, DateTimeOffset ht)
    {
        // Deterministic sample: hash order instead of random(), so reruns train on the same rows.
        var rows = await c.QueryAsync<DelayRow>($"""
            select d.route_id as Route, {DayTypes.Sql.Replace("scheduled_at", "d.scheduled_at")} as DayType,
                   extract(hour from d.scheduled_at at time zone 'America/Montreal')::real as Hour,
                   d.stop_sequence::real as StopSequence,
                   coalesce(br.med, 0)::real as RouteHourMedian,
                   coalesce(case when bs.n >= 5 then bs.med end, br.med, 0)::real as StopBaseline,
                   d.delay_s::real as Label
            from stop_delays d
            left join b_route br on br.route_id = d.route_id and br.hour = extract(hour from d.scheduled_at at time zone 'America/Montreal')::int
                 and br.day_type = {DayTypes.Sql.Replace("scheduled_at", "d.scheduled_at")}
            left join b_stop bs on bs.route_id = d.route_id and bs.stop_id = d.stop_id and bs.hour = br.hour and bs.day_type = br.day_type
            where {where}
            order by hashtext(d.trip_id || d.stop_sequence::text || d.start_date::text)
            limit {limit}
            """, new { hf = hf.UtcDateTime, ht = ht.UtcDateTime });
        return rows.ToList();
    }
}

/// <summary>Serves "will my bus be late?": the active model when it beat the baseline, otherwise the baseline itself.</summary>
public sealed class DelayPredictor(NpgsqlDataSource db)
{
    private readonly Lock _lock = new();
    private (long Id, PredictionEngine<DelayRow, DelayScore> Engine, double P10, double P90)? _model;

    public async Task<PredictionDto> PredictAsync(string route, string stop, DateOnly date, TimeOnly time)
    {
        var dayType = DayTypes.Of(date);
        var hour = time.Hour;
        await using var c = await db.OpenConnectionAsync();
        var hist = new DelayHistogram();
        var stopRows = await c.QueryAsync<int>($"""
            select delay_s from stop_delays
            where route_id = @route and stop_id = @stop
              and extract(hour from scheduled_at at time zone 'America/Montreal') = @hour and {DayTypes.Sql} = @dayType
            """, new { route, stop, hour, dayType });
        foreach (var d in stopRows) hist.Add(d);
        var level = "stop";
        if (hist.N < 10)
        {
            hist = new DelayHistogram();
            var routeRows = await c.QueryAsync<int[]>("""
                select hist from route_hourly
                where route_id = @route and extract(hour from hour_start at time zone 'America/Montreal') = @hour
                  and case extract(isodow from hour_start at time zone 'America/Montreal') when 6 then 'saturday' when 7 then 'sunday' else 'weekday' end = @dayType
                """, new { route, hour, dayType });
            foreach (var h in routeRows) hist.Add(h);
            level = "route";
        }
        var eval = await EvaluationAsync(c);
        if (hist.N < 10)
            return new PredictionDto("none", null, null, null, null, hist.N,
                "Not enough history for this route, hour and day type yet. Data collection has to run for a while first.", eval);

        var median = hist.Quantile(0.5)!.Value;
        var model = await ActiveModelAsync(c);
        if (model is { } m && level == "stop")
        {
            var seq = await c.ExecuteScalarAsync<int?>("""
                select min(st.stop_sequence) from stop_times st join gtfs_feeds f on f.feed_id = st.feed_id and f.active
                join trips t on t.feed_id = st.feed_id and t.trip_id = st.trip_id
                where t.route_id = @route and st.stop_id = @stop
                """, new { route, stop }) ?? 0;
            var routeMedian = await c.ExecuteScalarAsync<double?>("""
                select percentile_cont(0.5) within group (order by delay_s) from stop_delays
                where route_id = @route and extract(hour from scheduled_at at time zone 'America/Montreal') = @hour
                """, new { route, hour }) ?? median;
            float score;
            lock (_lock)
                score = m.Engine.Predict(new DelayRow
                {
                    Route = route, DayType = dayType, Hour = hour, StopSequence = seq,
                    RouteHourMedian = (float)routeMedian, StopBaseline = (float)median,
                }).Score;
            return new PredictionDto("model", score, score + m.P10, score + m.P90, hist.OnTimeShare(), hist.N,
                "FastTree model (it beat the baseline on the hold-out week). Range = model ± hold-out error spread; on-time share from history.", eval);
        }
        return new PredictionDto(level == "stop" ? "baseline" : "route-baseline", median, hist.Quantile(0.1), hist.Quantile(0.9), hist.OnTimeShare(), hist.N,
            level == "stop"
                ? "Historical median for this route, stop, hour and day type (the baseline)."
                : "Not enough arrivals at this stop yet: route-wide history for this hour and day type.", eval);
    }

    public async Task<EvaluationDto> EvaluationAsync()
    {
        await using var c = await db.OpenConnectionAsync();
        return await EvaluationAsync(c);
    }

    private static async Task<EvaluationDto> EvaluationAsync(NpgsqlConnection c)
    {
        var days = await c.ExecuteScalarAsync<double?>("select extract(epoch from max(scheduled_at) - min(scheduled_at)) / 86400 from stop_delays") ?? 0;
        var m = await c.QueryFirstOrDefaultAsync<(DateTime TrainedAt, DateTime HoldoutFrom, DateTime HoldoutTo, int TrainRows, int HoldoutRows,
            double MaeModel, double MaeBaseline, bool Beats)>("""
            select trained_at, holdout_from, holdout_to, train_rows, holdout_rows, mae_model, mae_baseline, beats_baseline
            from models order by trained_at desc limit 1
            """);
        if (m.TrainedAt == default)
            return new EvaluationDto(null, null, null, null, null, null, null, false, days, ModelTrainer.MinDataDays,
                $"No model yet: {days:0.0} of {ModelTrainer.MinDataDays} days of history collected. Predictions use the baseline.");
        static DateTimeOffset U(DateTime d) => new(DateTime.SpecifyKind(d, DateTimeKind.Utc));
        return new EvaluationDto(U(m.TrainedAt), U(m.HoldoutFrom), U(m.HoldoutTo), m.TrainRows, m.HoldoutRows, m.MaeModel, m.MaeBaseline, m.Beats,
            days, ModelTrainer.MinDataDays,
            m.Beats ? $"Model MAE {m.MaeModel:0} s vs baseline {m.MaeBaseline:0} s on the hold-out week: the model is used."
                    : $"Model MAE {m.MaeModel:0} s vs baseline {m.MaeBaseline:0} s on the hold-out week: the model does not beat the baseline, so the baseline is shown.");
    }

    private async Task<(long Id, PredictionEngine<DelayRow, DelayScore> Engine, double P10, double P90)?> ActiveModelAsync(NpgsqlConnection c)
    {
        var row = await c.QueryFirstOrDefaultAsync<(long Id, double P10, double P90)>(
            "select model_id, residual_p10, residual_p90 from models where active order by trained_at desc limit 1");
        if (row.Id == 0) return null;
        lock (_lock) if (_model is { } cached && cached.Id == row.Id) return cached;
        var bytes = await c.ExecuteScalarAsync<byte[]>("select data from models where model_id = @id", new { id = row.Id });
        var ml = new MLContext(seed: 42);
        using var ms = new MemoryStream(bytes!);
        var t = ml.Model.Load(ms, out _);
        var engine = ml.Model.CreatePredictionEngine<DelayRow, DelayScore>(t);
        lock (_lock) _model = (row.Id, engine, row.P10, row.P90);
        return _model;
    }
}
