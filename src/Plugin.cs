using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;

[assembly: System.Runtime.InteropServices.Guid("5a87a574-062b-4d64-8daf-acd4ee0b5e91")]

namespace Jellyfin.Plugin.ModernSearch;

public sealed class Configuration : BasePluginConfiguration
{
    public bool Enabled { get; set; } = true;
    public bool EnablePinyin { get; set; } = true;
    public bool EnableLooseMatching { get; set; } = true;
}

public sealed class Plugin : BasePlugin<Configuration>, IHasWebPages
{
    private static Plugin? _instance;
    internal static Configuration Settings => _instance?.Configuration ?? new Configuration { Enabled = false };

    public Plugin(IApplicationPaths paths, IXmlSerializer serializer) : base(paths, serializer) => _instance = this;
    public override string Name => "Modern Search";
    public override string Description => "多语种标题检索，支持简繁、拼音、混拼和关键词乱序。";
    public override Guid Id => new("5a87a574-062b-4d64-8daf-acd4ee0b5e91");

    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = "ModernSearch",
            DisplayName = Name,
            EmbeddedResourcePath = $"{GetType().Namespace}.config.html"
        };
    }
}

public sealed class Services : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost applicationHost)
    {
        services.AddSingleton<SearchIndex>();
        services.AddHostedService(sp => sp.GetRequiredService<SearchIndex>());
    }
}
