// Windows-only (plan 024): update services, kept apart from the composition root.

using System.Windows;
using Cue.Core.Agents.Orchestrator;
using Cue.Core.Logging;
using Cue.Core.Updates;
using Cue.Platform.Windows.Updates;
using Microsoft.Extensions.DependencyInjection;

namespace Cue.App.Updates;

public static class UpdateRegistration
{
    public static IServiceCollection AddCueUpdates(this IServiceCollection services, string[] restartArguments)
    {
        services.AddSingleton<IUpdateInstaller>(p =>
        {
            var orchestrator = p.GetRequiredService<CallOrchestrator>();
            return new VelopackUpdateInstaller(
                () => orchestrator.State != CallSessionState.Idle || orchestrator.IsUpdatingMemory || orchestrator.IsCompactingMemory,
                () => Application.Current.Dispatcher.BeginInvoke(() => Application.Current.Shutdown(0)),
                restartArguments,
                SignerPin.Current);
        });
        services.AddSingleton(p => new ReleaseUpdater(
            UpdateIdentity.Version,
            UpdateIdentity.AssetPattern(UpdateIdentity.Runtime),
            p.GetRequiredService<IUpdateInstaller>(),
            log: p.GetRequiredService<CueLogger>()));
        services.AddSingleton<UpdateViewModel>();
        return services;
    }
}
