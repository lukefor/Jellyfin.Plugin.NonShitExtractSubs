using System;
using System.Linq;
using Jellyfin.Plugin.NonShitExtractSubs.Cache;
using Jellyfin.Plugin.NonShitExtractSubs.Commands;
using Jellyfin.Plugin.NonShitExtractSubs.Decorators;
using MediaBrowser.Controller;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.NonShitExtractSubs;

/// <summary>
/// Registers the plugin's services and wraps the core services whose behaviour it changes.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<SubtitleCache>();
        serviceCollection.AddSingleton<VideoEnumerator>();
        serviceCollection.AddSingleton<FfmpegCommandBuilder>();

        // Plugin services are registered after core's, so these replace the core registrations.
        Decorate<ISubtitleEncoder>(serviceCollection, (sp, inner) => ActivatorUtilities.CreateInstance<FixUpSubtitleEncoder>(sp, inner));
        Decorate<IExternalDataManager>(serviceCollection, (sp, inner) => ActivatorUtilities.CreateInstance<PreservingExternalDataManager>(sp, inner));
    }

    private static void Decorate<TService>(IServiceCollection services, Func<IServiceProvider, TService, TService> decorator)
        where TService : class
    {
        var descriptor = services.LastOrDefault(d => d.ServiceType == typeof(TService) && !d.IsKeyedService);
        if (descriptor is null)
        {
            return;
        }

        services.Remove(descriptor);

        Func<IServiceProvider, TService> createInner;
        if (descriptor.ImplementationInstance is TService instance)
        {
            createInner = _ => instance;
        }
        else if (descriptor.ImplementationFactory is { } factory)
        {
            createInner = sp => (TService)factory(sp);
        }
        else if (descriptor.ImplementationType is { } type)
        {
            createInner = sp => (TService)ActivatorUtilities.CreateInstance(sp, type);
        }
        else
        {
            services.Add(descriptor);
            return;
        }

        services.Add(ServiceDescriptor.Describe(typeof(TService), sp => decorator(sp, createInner(sp)), descriptor.Lifetime));
    }
}
