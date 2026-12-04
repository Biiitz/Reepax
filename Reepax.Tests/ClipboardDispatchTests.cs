using Reepax.Services.Storage;
using Reepax.Services.SystemIntegration;
using Reepax.ViewModels;
using Xunit;

namespace Reepax.Tests;

public sealed class ClipboardDispatchTests : IDisposable
{
    private const string First = "https://files.example.invalid/first.zip";
    private const string Second = "https://files.example.invalid/second.zip";
    private const string Third = "https://files.example.invalid/third.zip";
    private readonly bool _previousTestEnvironment = ClipboardMonitorService.IsTestEnvironment;
    private readonly bool _previousEnabled = SettingsService.Instance.Settings.EnableClipboardMonitor;
    private readonly ClipboardMonitorService _monitor =
        (ClipboardMonitorService)Activator.CreateInstance(typeof(ClipboardMonitorService), nonPublic: true)!;

    public ClipboardDispatchTests()
    {
        ClipboardMonitorService.IsTestEnvironment = true;
        SettingsService.Instance.Settings.EnableClipboardMonitor = true;
    }

    [Fact]
    public async Task ClipboardMessageBurst_ReadsEachFormatOnceFromTheLatestCopy()
    {
        var delivered = new List<string>();
        _monitor.Start(new IntPtr(1), links => { delivered.AddRange(links); return true; });
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clipboard = new ClipboardUpdates(_monitor) { BeforeRead = () => release.Task };

        Task first = clipboard.Notify();
        clipboard.Sequence++;
        Task second = clipboard.Notify();
        clipboard.Sequence++;
        clipboard.Html = $"<a href=\"{Second}\">Download</a>";
        clipboard.Text = Third;
        Task third = clipboard.Notify();
        release.SetResult();
        await Task.WhenAll(first, second, third).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, clipboard.HtmlReads);
        Assert.Equal(1, clipboard.TextReads);
        Assert.Equal(1, clipboard.ScheduledReads);
        Assert.Equal(new[] { Second, Third }, delivered);

        await clipboard.Notify();
        Assert.Equal(1, clipboard.HtmlReads);
        Assert.Equal(1, clipboard.TextReads);
        Assert.Equal(new[] { Second, Third }, delivered);
    }

    [Fact]
    public async Task SequenceChangeAfterRead_DeliversLatestCopyWithoutAnotherIndependentRead()
    {
        var delivered = new List<string>();
        _monitor.Start(new IntPtr(1), links => { delivered.AddRange(links); return true; });
        var clipboard = new ClipboardUpdates(_monitor);
        int checksAfterReading = 0;
        Task notification = Task.CompletedTask;
        clipboard.SequenceCheck = () =>
        {
            if (clipboard.TextReads != 1 || ++checksAfterReading != 2) return;
            clipboard.Sequence++;
            clipboard.Text = Second;
            notification = Task.WhenAll(clipboard.Notify(), clipboard.Notify(), clipboard.Notify());
        };

        await clipboard.Notify().WaitAsync(TimeSpan.FromSeconds(5));
        await notification.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, clipboard.TextReads);
        Assert.Equal(2, clipboard.ScheduledReads);
        Assert.Equal(new[] { Second }, delivered);
    }

    [Fact]
    public async Task Restart_ClearsQueuedReadAndProcessesOnlyTheNewNotification()
    {
        int oldHandoffs = 0;
        var delivered = new List<string>();
        _monitor.Start(new IntPtr(1), _ => { oldHandoffs++; return true; });
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clipboard = new ClipboardUpdates(_monitor) { BeforeRead = () => release.Task };
        Task oldChange = clipboard.Notify();

        _monitor.Stop();
        _monitor.Start(new IntPtr(2), links => { delivered.AddRange(links); return true; });
        var releaseNew = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        clipboard.BeforeRead = () => releaseNew.Task;
        clipboard.Sequence++;
        clipboard.Text = Second;
        Task newChange = clipboard.Notify();
        release.SetResult();
        await oldChange.WaitAsync(TimeSpan.FromSeconds(5));

        int readsBeforeRelease = clipboard.TextReads;
        releaseNew.SetResult();
        await newChange.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, readsBeforeRelease);
        Assert.Equal(0, oldHandoffs);
        Assert.Equal(1, clipboard.TextReads);
        Assert.Equal(new[] { Second }, delivered);
    }

    [Fact]
    public async Task ClipboardMessages_SuppressSelfCopyAndKeepRejectedExternalCopiesRetryable()
    {
        bool accept = false;
        var delivered = new List<string>();
        _monitor.Start(new IntPtr(1), links => { delivered.AddRange(links); return accept; });
        var clipboard = new ClipboardUpdates(_monitor) { Sequence = 4200 };
        ClipboardMonitorService.RegisterInternalCopy(clipboard.Text, clipboard.Sequence);

        await clipboard.Notify();
        Assert.Empty(delivered);

        clipboard.Sequence++;
        await clipboard.Notify();
        Assert.Equal(new[] { First }, delivered);
        accept = true;
        await clipboard.Notify();
        await clipboard.Notify();
        Assert.Equal(3, clipboard.TextReads);
        Assert.Equal(new[] { First, First }, delivered);

        clipboard.Sequence++;
        await clipboard.Notify();
        Assert.Equal(4, clipboard.TextReads);
        Assert.Equal(new[] { First, First, First }, delivered);
    }

    [Fact]
    public async Task SettingsToggle_InvalidatesAReadEvenWhenImmediatelyReenabled()
    {
        var monitor = ClipboardMonitorService.Instance;
        var viewModel = new MainViewModel();
        var delivered = new List<string>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clipboard = new ClipboardUpdates(monitor) { BeforeRead = () => release.Task };
        Assert.False(monitor.IsListening);
        monitor.Start(new IntPtr(1), links => { delivered.AddRange(links); return false; });
        try
        {
            Task oldChange = clipboard.Notify();
            viewModel.ToggleClipboardMonitor();
            Assert.False(viewModel.EnableClipboardMonitor);
            await clipboard.Notify().WaitAsync(TimeSpan.FromSeconds(5));
            viewModel.ToggleClipboardMonitor();
            release.SetResult();
            await oldChange.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, clipboard.ScheduledReads);
            Assert.Equal(0, clipboard.TextReads);
            Assert.Empty(delivered);

            clipboard.Sequence++;
            clipboard.Text = Second;
            await clipboard.Notify();
            Assert.Equal(1, clipboard.TextReads);
            Assert.Equal(new[] { Second }, delivered);
        }
        finally
        {
            monitor.Stop();
            release.TrySetResult();
        }
    }

    [Fact]
    public void NewCopyOfSameLink_IsDeliveredAfterPreviousHandoffEnds()
    {
        var received = new List<string>();
        _monitor.Start(new IntPtr(1), links => { received.Add(Assert.Single(links)); return true; });

        _monitor.DispatchDetectedLinks(new() { First }, 1);
        _monitor.DispatchDetectedLinks(new() { First }, 1);
        _monitor.DispatchDetectedLinks(new(), 2);
        _monitor.DispatchDetectedLinks(new() { First }, 3);
        _monitor.DispatchDetectedLinks(new() { First }, 3);

        Assert.Equal(new[] { First, First }, received);
    }

    [Fact]
    public void RejectedHandoff_CanBeRetriedAndPreservesPreviousDuplicateProtection()
    {
        bool acceptSecond = false;
        var received = new List<string>();
        bool Accept(List<string> links)
        {
            received.Add(Assert.Single(links));
            return links[0] != Second || acceptSecond;
        }
        _monitor.Start(new IntPtr(1), links => Accept(links));
        _monitor.DispatchDetectedLinks(new() { First }, 1);
        _monitor.DispatchDetectedLinks(new() { Second }, 2);
        _monitor.DispatchDetectedLinks(new() { First }, 1);
        _monitor.DispatchDetectedLinks(new() { Second }, 2);
        acceptSecond = true;
        _monitor.DispatchDetectedLinks(new() { Second }, 2);
        _monitor.DispatchDetectedLinks(new() { Second }, 2);
        Assert.Equal(new[] { First, Second, Second, Second }, received);
    }

    [Fact]
    public void FailedHandoff_DoesNotPreventRetry()
    {
        int attempts = 0;
        bool Accept(List<string> links)
        {
            if (++attempts == 1) throw new InvalidOperationException("Sample handoff failure.");
            return true;
        }
        _monitor.Start(new IntPtr(1), links => Accept(links));
        Assert.Throws<InvalidOperationException>(() => _monitor.DispatchDetectedLinks(new() { First }, 1));
        _monitor.DispatchDetectedLinks(new() { First }, 1);
        _monitor.DispatchDetectedLinks(new() { First }, 1);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public void NestedHandoff_SuppressesBurstsAndKeepsTheLatestAcceptedChange()
    {
        var received = new List<string>();
        bool Accept(List<string> links)
        {
            received.Add(Assert.Single(links));
            _monitor.DispatchDetectedLinks(new(links), links[0] == First ? 1u : 2u);
            if (links[0] == First) _monitor.DispatchDetectedLinks(new() { Second }, 2);
            return true;
        }
        _monitor.Start(new IntPtr(1), links => Accept(links));
        _monitor.DispatchDetectedLinks(new() { First }, 1);
        _monitor.DispatchDetectedLinks(new() { Second }, 2);
        Assert.Equal(new[] { First, Second }, received);
    }

    [Fact]
    public void RejectedHandoff_AfterListenerRestartCanBeAccepted()
    {
        bool accepted = false;
        int attempts = 0;
        bool Accept(List<string> links) { attempts++; return accepted; }
        _monitor.Start(new IntPtr(1), links => Accept(links));
        _monitor.DispatchDetectedLinks(new() { First }, 1);
        _monitor.Stop();
        Assert.False(_monitor.IsListening);
        _monitor.DispatchDetectedLinks(new() { First }, 1);
        accepted = true;
        _monitor.Start(new IntPtr(1), links => Accept(links));
        Assert.True(_monitor.IsListening);
        _monitor.DispatchDetectedLinks(new() { First }, 1);
        _monitor.DispatchDetectedLinks(new() { First }, 1);
        Assert.Equal(2, attempts);
    }

    public void Dispose()
    {
        _monitor.Dispose();
        ClipboardMonitorService.IsTestEnvironment = _previousTestEnvironment;
        SettingsService.Instance.Settings.EnableClipboardMonitor = _previousEnabled;
    }

    private sealed class ClipboardUpdates(ClipboardMonitorService monitor)
    {
        private readonly SemaphoreSlim _dispatcher = new(1);
        public Func<Task> BeforeRead { get; set; } = () => Task.CompletedTask;
        public Action? SequenceCheck { get; set; }
        public uint Sequence { get; set; } = 4100;
        public string? Html { get; set; }
        public string Text { get; set; } = First;
        public int ScheduledReads { get; private set; }
        public int HtmlReads { get; private set; }
        public int TextReads { get; private set; }

        public Task Notify() => monitor.ProcessClipboardChangeAsync(GetSequence, ReadData, Schedule);

        private async Task Schedule(Func<Task> read)
        {
            ScheduledReads++;
            await BeforeRead();
            await _dispatcher.WaitAsync();
            try { await read(); }
            finally { _dispatcher.Release(); }
        }

        private uint GetSequence()
        {
            SequenceCheck?.Invoke();
            return Sequence;
        }

        private (string? Html, string? Text) ReadData()
        {
            HtmlReads++;
            TextReads++;
            return (Html, Text);
        }
    }
}
