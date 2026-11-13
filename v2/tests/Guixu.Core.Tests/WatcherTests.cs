using System.Text.Json;
using System.Text.Json.Nodes;
using static Guixu.Core.Tests.TestFiles;

namespace Guixu.Core.Tests;

/// <summary>移植自 1.4.0 的 test_session_watcher.py 和 test_reliability.py 中的监测策略测试。</summary>
public sealed class WatcherTests : IDisposable
{
    private readonly TempDir _temp = new();
    private readonly string _source;
    private double _now;

    public WatcherTests() => _source = _temp.Dir("incoming");

    public void Dispose() => _temp.Dispose();

    private WatchConfig Watch(string id = "watch", string? source = null) => new()
    {
        Id = id, Source = source ?? _source, ProfileId = "one", Enabled = true,
        NewOnly = true, Baseline = [], Excluded = [],
    };

    private WatchScanner Immediate() => new(settleSeconds: 0, retrySeconds: 0, clock: () => _now);

    private static string Json(List<WatchConfig> watches) =>
        JsonSerializer.SerializeToNode(watches, GuixuJson.Compact.ListWatchConfig)!.ToJsonString();

    [Fact]
    public void Pending_session_round_trip_and_invalid_state()
    {
        var store = new SessionState(_temp.At("pending.json"));
        Assert.Empty(store.Load());
        var state = new JsonObject
        {
            ["paths"] = new JsonArray("C:/样例/a.txt", "C:/样例/b"), ["selected_id"] = "abc",
            ["recursive"] = true, ["extensions"] = "pdf",
        };
        store.Save(state);
        Assert.True(JsonNode.DeepEquals(state, store.Load()));
        File.WriteAllText(store.FilePath, "{broken");
        Assert.Empty(store.Load());
    }

    [Fact]
    public void Watcher_waits_for_stability_and_retries_after_change()
    {
        var file = Put(_source, "报告.txt", "first");
        var watch = new WatchConfig { Id = "one", Source = _source, ProfileId = "dest", Enabled = true };
        var store = new WatchStore(_temp.At("watchers.json"));
        store.SaveWatches([watch]);
        Assert.Equal(Json([watch]), Json(store.LoadWatches()));
        var scanner = new WatchScanner(settleSeconds: 4, retrySeconds: 60, clock: () => _now);
        Assert.Null(scanner.Ready([watch]));
        _now = 5;
        var found = scanner.Ready([watch])!.Value;
        Assert.Equal([file], found.Paths);
        scanner.MarkAttempted(found.Watch, found.Paths);
        Assert.Null(scanner.Ready([watch]));
        File.WriteAllText(file, "changed content");
        _now = 6;
        Assert.Null(scanner.Ready([watch]));
        _now = 11;
        Assert.Equal([file], scanner.Ready([watch])!.Value.Paths);
        watch.Enabled = false;
        Assert.Null(scanner.Ready([watch]));
    }

    [Fact]
    public void New_only_preserves_old_and_changed_old_after_restart()
    {
        var old = Put(_source, "old.txt", "old");
        var watch = Watch();
        watch.Baseline = WatchScanner.Baseline(_source);
        var store = new WatchStore(_temp.At("watchers.json"));
        store.SaveWatches([watch]);
        File.WriteAllText(old, "changed old content");
        var fresh = Put(_source, "new.txt", "new");
        var watches = new WatchStore(store.FilePath).LoadWatches();
        var scanner = Immediate();
        Assert.Null(scanner.Ready(watches));
        Assert.Equal([fresh], scanner.Ready(watches)!.Value.Paths);
    }

    [Fact]
    public void Undo_exclusion_survives_restart_and_can_be_released()
    {
        var restored = Put(_source, "restored.txt", "restored");
        var watch = Watch();
        watch.Excluded = [Paths.Key(restored)];
        var store = new WatchStore(_temp.At("watchers.json"));
        store.SaveWatches([watch]);
        var loaded = store.LoadWatches();
        var scanner = Immediate();
        Assert.Null(scanner.Ready(loaded));
        Assert.Null(scanner.Ready(loaded));
        loaded[0].Excluded = [];
        Assert.Null(scanner.Ready(loaded));
        Assert.Equal([restored], scanner.Ready(loaded)!.Value.Paths);
    }

    [Fact]
    public void Sources_are_served_in_rotation()
    {
        var other = _temp.Dir("other");
        Put(_source, "one.txt", "one");
        Put(other, "two.txt", "two");
        List<WatchConfig> watches = [Watch(), Watch("second", other)];
        var scanner = Immediate();
        scanner.Ready(watches);
        var first = scanner.Ready(watches)!.Value;
        var next = scanner.Ready(watches)!.Value;
        Assert.NotEqual(first.Watch.Id, next.Watch.Id);
    }

    [Fact]
    public void Bad_watch_structure_recovers_backup()
    {
        var watch = Watch();
        var store = new WatchStore(_temp.At("watchers.json"));
        store.SaveWatches([watch]);
        var disabled = Watch();
        disabled.Enabled = false;
        store.SaveWatches([disabled]);
        File.WriteAllText(store.FilePath, """[{"id":"oops"}]""");
        var resumed = new WatchStore(store.FilePath);
        Assert.Equal(Json([watch]), Json(resumed.LoadWatches()));
        Assert.NotEmpty(resumed.Warning);
    }
}
