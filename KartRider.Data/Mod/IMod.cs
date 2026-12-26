using System;

namespace KartRider;

public interface IMod
{
    string Name { get; }
    string Version { get; }
    string Description { get; }
    bool IsDependencyMod => false; // 依赖Mod不会被卸载

    void OnInitialize();
    void OnUninitialize();
}

/// <summary>可选扩展：返回本次启动的 JSON，返回 null 表示不接管。由 Launcher 统一编码。</summary>
public interface ILaunchParameterProvider
{
    string? GetLaunchParameters(ushort clientVersion);
}
