// Plan 025 (carry-over from plan 022): a long call rebuilds HUD sections and recreates charts thousands of times.
// The window is shown far off screen, without activation, so charts really render. Opt-in: set CUE_SOAK=1.

using System.Diagnostics;
using System.Globalization;
using System.Windows;
using Cue.App.Hud;
using Cue.Core.Models;
using Xunit.Abstractions;

namespace Cue.App.Tests;

[Trait("Category", "Device")]
public sealed class HudChurnSoakTests(ITestOutputHelper output) : IDisposable
{
    private const int Batches = 20;
    private const int UpdatesPerBatch = 150; // 3000 updates: one every 3.6 s for three hours

    private readonly HudSandbox _sandbox = new();

    public void Dispose() => _sandbox.Dispose();

    [HudSoakFact]
    public void ThousandsOfCardUpdatesDoNotAccumulate()
    {
        Cue.Core.Agents.Orchestrator.CallOrchestrator orchestrator = null!;
        HudView view = null!;
        Window window = null!;
        Sta.Run(() =>
        {
            orchestrator = _sandbox.Orchestrator();
            view = new HudView(orchestrator, _sandbox.Settings, new HudActions());
            window = new Window
            {
                Content = view,
                Width = 420,
                Height = 800,
                Left = -20_000,
                Top = -20_000,
                ShowActivated = false,
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.None,
            };
            window.Show();
        });

        var heap = new List<long>();
        using var process = Process.GetCurrentProcess();
        var update = 0;
        for (var batch = 0; batch < Batches; batch++)
        {
            for (var i = 0; i < UpdatesPerBatch; i++, update++)
            {
                var n = update;
                Sta.Run(() =>
                {
                    var title = $"Topic {n % 12}";
                    CardVisual visual = (n % 3) switch
                    {
                        0 => new CardVisual.Chart(new ChartVisual(
                            [new ChartPoint("Q1", n % 40), new ChartPoint("Q2", 19), new ChartPoint("Q3", 27)], ChartStyle.Bar, "k")),
                        1 => new CardVisual.Chart(new ChartVisual(
                            [new ChartPoint("Jan", 3), new ChartPoint("Feb", n % 9), new ChartPoint("Mar", 4)], ChartStyle.Line)),
                        _ => new CardVisual.Checklist([new ChecklistItem($"Step {n}")]),
                    };
                    orchestrator.UpsertTipCard(
                        null, title, new TipCard(TipKind.Answer, title, [$"update {n}"], visual: visual, topicKey: title));
                    Sta.Pump();
                });
            }

            Sta.Run(Sta.Pump);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            process.Refresh();
            heap.Add(GC.GetTotalMemory(forceFullCollection: true));
            output.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"updates {update,5}: heap {heap[^1] / 1_048_576.0:0.0} MB, working set {process.WorkingSet64 / 1_048_576} MB, handles {process.HandleCount}, cpu {process.TotalProcessorTime.TotalSeconds:0} s, cards {orchestrator.Tips.Count}"));
        }

        Sta.Run(() =>
        {
            view.Detach();
            window.Close();
        });
        Assert.True(heap[^1] < heap[4] * 2, $"heap grew from {heap[4]} to {heap[^1]} bytes");
    }

    private sealed class HudSoakFactAttribute : FactAttribute
    {
        public HudSoakFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("CUE_SOAK") != "1")
            {
                Skip = "Opt-in soak (plan 025): set CUE_SOAK=1";
            }
        }
    }
}
