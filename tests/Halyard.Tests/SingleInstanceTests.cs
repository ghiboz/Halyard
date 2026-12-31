using Halyard.App;

namespace Halyard.Tests;

public class SingleInstanceTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);
    private readonly string _id = "halyard-" + Guid.NewGuid().ToString("N")[..8];

    [Fact]
    public async Task A_second_start_passes_its_arguments_to_the_first()
    {
        using var first = SingleInstance.Start(_id, []);
        Assert.True(first.IsFirst);
        var received = new TaskCompletionSource<string[]>();
        first.Activated += args => received.TrySetResult(args);

        string[] sent = ["C:\\Laps\\giro più veloce.json", "", "--open"];
        using var second = SingleInstance.Start(_id, sent);
        Assert.False(second.IsFirst);
        Assert.True(second.NotifiedFirst);
        Assert.Equal(string.Join('|', sent), string.Join('|', await received.Task.WaitAsync(Soon)));
    }

    [Fact]
    public async Task Starts_before_the_first_handler_are_kept()
    {
        using var first = SingleInstance.Start(_id, []);
        using (SingleInstance.Start(_id, ["one"])) { }
        using (SingleInstance.Start(_id, ["two"])) { }

        var received = new List<string>();
        var both = new TaskCompletionSource();
        first.Activated += args =>
        {
            lock (received)
            {
                received.Add(args[0]);
                if (received.Count == 2) both.TrySetResult();
            }
        };
        await both.Task.WaitAsync(Soon);
        Assert.Equal("one,two", string.Join(',', received.Order()));
    }

    [Fact]
    public async Task Many_starts_at_once_all_arrive()
    {
        using var first = SingleInstance.Start(_id, []);
        var count = 0;
        var all = new TaskCompletionSource();
        first.Activated += _ =>
        {
            if (Interlocked.Increment(ref count) == 10) all.TrySetResult();
        };
        // A thread each, as if they were processes: on the pool they would take the threads the first one needs.
        var told = 0;
        var starts = Enumerable.Range(0, 10).Select(i => new Thread(() =>
        {
            using var other = SingleInstance.Start(_id, [i.ToString()]);
            if (other.NotifiedFirst) Interlocked.Increment(ref told);
        })).ToList();
        starts.ForEach(t => t.Start());
        starts.ForEach(t => t.Join());
        Assert.Equal(10, told);
        await all.Task.WaitAsync(Soon);
    }

    [Fact]
    public void After_closing_a_new_start_is_a_first_one()
    {
        using (var first = SingleInstance.Start(_id, [])) Assert.True(first.IsFirst);
        using var next = SingleInstance.Start(_id, []);
        Assert.True(next.IsFirst);
    }

    [Fact]
    public void Different_apps_do_not_meet()
    {
        using var one = SingleInstance.Start(_id, []);
        using var other = SingleInstance.Start(_id + "-other", []);
        Assert.True(one.IsFirst);
        Assert.True(other.IsFirst);
    }

    [Fact]
    public void An_id_with_slashes_is_refused() =>
        Assert.Throws<ArgumentException>(() => { SingleInstance.Start(@"Global\App", []); });
}
