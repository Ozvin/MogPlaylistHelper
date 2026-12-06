using Dalamud.Configuration;
using System;

namespace MogPlaylistHelper;

/// <summary>插件自身的配置（会保存到 Dalamud 的 pluginConfigs 里）</summary>
public sealed class PluginConfig : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    /// <summary>Penumbra 的 mod 根目录；留空则自动探测</summary>
    public string PenumbraRoot { get; set; } = "";
}
