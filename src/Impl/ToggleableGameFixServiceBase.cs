using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Convars;
using SwiftlyS2.Shared.Events;
using ZombiEden.CS2.SwiftlyS2.Fixes.Interface;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl;

/// <summary>
/// 单布尔 ConVar 开关控制的游戏修复服务基类：统一安装/卸载与按开关动态挂卸 Hook。
/// </summary>
public abstract class ToggleableGameFixServiceBase(ISwiftlyCore core, ILogger logger) : IGameFixService
{
    protected ISwiftlyCore Core { get; } = core;
    protected ILogger Logger { get; } = logger;
    protected IConVar<bool>? EnableConVar { get; private set; }
    protected bool Installed { get; private set; }
    protected bool Enabled { get; private set; }

    public abstract string ServiceName { get; }
    protected abstract string ConVarName { get; }
    protected abstract string ConVarDescription { get; }
    protected virtual bool DefaultEnabled => false;

    public void Install()
    {
        if (Installed)
            return;

        OnInstall();

        EnableConVar = Core.ConVar.CreateOrFind(
            ConVarName,
            ConVarDescription,
            DefaultEnabled,
            ConvarFlags.SERVER_CAN_EXECUTE);

        Core.Event.OnConVarValueChanged += OnConVarValueChanged;
        Installed = true;

        if (EnableConVar.Value)
        {
            OnEnable();
            Enabled = true;
        }

        Logger.LogInformation("{ServiceName} 安装完成，当前启用状态: {Enabled}", ServiceName, Enabled);
    }

    public void Uninstall()
    {
        var wasInstalled = Installed;
        Installed = false;

        Core.Event.OnConVarValueChanged -= OnConVarValueChanged;
        OnDisable();
        Enabled = false;
        OnUninstall();
        EnableConVar = null;

        if (wasInstalled)
            Logger.LogInformation("{ServiceName} 已卸载。", ServiceName);
    }

    protected virtual void OnInstall() { }
    protected virtual void OnUninstall() { }
    protected abstract void OnEnable();
    protected abstract void OnDisable();

    /// <summary>
    /// 供子类在外部生命周期事件（如切图重置 ConVar）时强制同步开关状态。
    /// </summary>
    protected void SetEnabledState(bool targetEnabled)
    {
        if (!Installed || Enabled == targetEnabled)
            return;

        if (targetEnabled)
            OnEnable();
        else
            OnDisable();

        Enabled = targetEnabled;
    }

    private void OnConVarValueChanged(IOnConVarValueChanged @event)
    {
        if (!Installed || EnableConVar is null || !string.Equals(@event.ConVarName, EnableConVar.Name, StringComparison.Ordinal))
            return;

        if (!Extensions.TryParseConVarBool(@event.NewValue, out var newValue))
        {
            Logger.LogWarning("{ServiceName} 收到无法解析的 ConVar 值: {Value}", ServiceName, @event.NewValue);
            return;
        }

        if (Enabled == newValue)
            return;

        try
        {
            if (newValue)
                OnEnable();
            else
                OnDisable();

            Enabled = newValue;
            Logger.LogInformation("{ServiceName} 开关切换为 {Enabled}", ServiceName, Enabled);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "{ServiceName} 切换开关为 {TargetEnabled} 失败。", ServiceName, newValue);
        }
    }
}
