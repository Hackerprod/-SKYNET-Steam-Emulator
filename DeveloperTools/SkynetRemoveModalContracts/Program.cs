using SKYNET.Aether.Client.Screens.Library;
using SKYNET.Aether.Client.Ui;

var contracts = new (string Name, Func<Task> Run)[]
{
    ("cancel and backdrop cancellation do not write", CancelDoesNotWrite),
    ("confirmed removal writes once and runs success cleanup", ConfirmWritesOnce),
    ("duplicate ids are coalesced ignoring case until cleanup finishes", DuplicateIdsCoalesce),
    ("other asks remain FIFO behind one visible modal", FifoSingleModal),
    ("a game that disappears while the ask waits is not written", MissingGameDoesNotWrite),
    ("owner cancellation releases a vanished game's ask and advances the queue", OwnerCancellationAdvancesQueue),
    ("failed config writes preserve failure outcome and skip cleanup", WriteFailureSkipsCleanup),
    ("sign-out cancels game-owned asks and retains options asks", SignOutCancelsGameAsks),
};

foreach (var (name, run) in contracts)
{
    await run();
    Console.WriteLine($"PASS {name}");
}

static async Task CancelDoesNotWrite()
{
    var fixture = new Fixture();
    var pending = fixture.Flow.RequestAsync("game-a");
    Equal("remove", fixture.Modals.Current?.Prefix);
    fixture.Modals.Answer(false); // same outcome for Cancel and backdrop handlers in ModalsView
    await pending;
    Equal(0, fixture.WriteCount);
    Equal(0, fixture.CleanupCount);
}

static async Task ConfirmWritesOnce()
{
    var fixture = new Fixture();
    var pending = fixture.Flow.RequestAsync("game-a");
    fixture.Modals.Answer(true);
    await pending;
    Equal(1, fixture.WriteCount);
    Equal(1, fixture.CleanupCount);
}

static async Task DuplicateIdsCoalesce()
{
    var fixture = new Fixture();
    var writeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseWrite = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var cleanupEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Write = async _ =>
    {
        fixture.WriteCount++;
        writeEntered.SetResult();
        return await releaseWrite.Task;
    };
    fixture.Cleanup = async _ =>
    {
        fixture.CleanupCount++;
        cleanupEntered.SetResult();
        await releaseCleanup.Task;
    };
    var first = fixture.Flow.RequestAsync("Game-A");
    fixture.Modals.Answer(true);
    await writeEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
    await fixture.Flow.RequestAsync("game-a");
    Equal(1, fixture.AskCount);
    Equal(1, fixture.WriteCount);
    releaseWrite.SetResult(true);
    await cleanupEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
    await fixture.Flow.RequestAsync("gAmE-a");
    Equal(1, fixture.AskCount);
    Equal(1, fixture.CleanupCount);
    releaseCleanup.SetResult();
    await first;
    var next = fixture.Flow.RequestAsync("GAME-A");
    Equal("remove", fixture.Modals.Current?.Prefix);
    fixture.Modals.Answer(false);
    await next;
}

static async Task FifoSingleModal()
{
    var fixture = new Fixture();
    var remove = fixture.Flow.RequestAsync("game-a");
    var background = fixture.Modals.AskAsync("diag", Modals.Info("diag", () => "background"));
    Equal("remove", fixture.Modals.Current?.Prefix);
    Equal(1, fixture.AskCount);
    fixture.Modals.Answer(false);
    await remove;
    Equal("info", fixture.Modals.Current?.Prefix);
    fixture.Modals.Answer(false);
    await background;
    Equal(0, fixture.WriteCount);
}

static async Task MissingGameDoesNotWrite()
{
    var fixture = new Fixture();
    var pending = fixture.Flow.RequestAsync("game-a");
    fixture.Exists = false;
    fixture.Modals.Answer(true);
    await pending;
    Equal(0, fixture.WriteCount);
}

static async Task OwnerCancellationAdvancesQueue()
{
    var fixture = new Fixture();
    var removal = fixture.Flow.RequestAsync("game-a");
    var background = fixture.Modals.AskAsync("background", Modals.Info("info", () => "background"));
    fixture.Modals.CancelOwner("GAME-A");
    await removal;
    Equal("info", fixture.Modals.Current?.Prefix);
    Equal(0, fixture.WriteCount);
    fixture.Modals.Answer(false);
    await background;
}

static async Task WriteFailureSkipsCleanup()
{
    var fixture = new Fixture();
    fixture.Write = _ => { fixture.WriteCount++; return Task.FromResult(false); };
    var pending = fixture.Flow.RequestAsync("game-a");
    fixture.Modals.Answer(true);
    await pending;
    Equal(1, fixture.WriteCount);
    Equal(0, fixture.CleanupCount);
}

static async Task SignOutCancelsGameAsks()
{
    var fixture = new Fixture();
    var removal = fixture.Flow.RequestAsync("game-a");
    var options = fixture.Modals.AskAsync("options", Modals.Confirm("options", "title", () => "options", "ok", true));
    fixture.Modals.CancelExcept("options");
    await removal;
    Equal("options", fixture.Modals.Current?.Prefix);
    Equal(0, fixture.WriteCount);
    fixture.Modals.Answer(false);
    await options;
}

static void Equal<T>(T expected, T? actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"Expected {expected}, got {actual}.");
}

sealed class Fixture
{
    public Modals Modals { get; } = new(() => { });
    public int WriteCount { get; set; }
    public int AskCount { get; private set; }
    public int CleanupCount { get; set; }
    public bool Exists { get; set; } = true;
    public Func<string, Task<bool>> Write { get; set; }
    public Func<string, Task> Cleanup { get; set; }
    public RemoveGameFlow Flow { get; }

    public Fixture()
    {
        Write = _ => { WriteCount++; return Task.FromResult(true); };
        Cleanup = _ => { CleanupCount++; return Task.CompletedTask; };
        Flow = new RemoveGameFlow(
            Ask,
            _ => Exists,
            id => Write(id),
            id => Cleanup(id));
    }

    private Task<bool> Ask(string id)
    {
        AskCount++;
        return Modals.AskAsync(id, Modals.Confirm("remove", "title", () => id, "remove", danger: true));
    }
}

namespace SKYNET.Client.Services
{
    internal sealed record LocText(string Display);

    internal static class Loc
    {
        public static string T(string key) => key;
    }
}
