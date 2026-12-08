using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Convars;
using SwiftlyS2.Shared.Events;
using ZombiEden.CS2.SwiftlyS2.Fixes.Interface;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl;

/// <summary>
/// 单布尔 ConVar 开关控制的游戏修复服务基类：统一幂等安装/卸载、失败回滚与按开关动态挂卸 Hook。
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
        {
            Logger.LogWarning("{ServiceName} 已安装，跳过重复安装。", ServiceName);
            return;
        }

        try
        {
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
        catch (Exception ex)
        {
            Logger.LogError(ex, "安装 {ServiceName} 失败。", ServiceName);
            UninstallCore(logUninstalled: false);
            throw;
        }
    }

    public void Uninstall() => UninstallCore(logUninstalled: true);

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
        {
            OnEnable();
            Enabled = true;
        }
        else
        {
            Enabled = false;
            OnDisable();
        }
    }

    private void UninstallCore(bool logUninstalled)
    {
        var wasInstalled = Installed;
        Installed = false;
        Enabled = false;

        try { Core.Event.OnConVarValueChanged -= OnConVarValueChanged; }
        catch (Exception ex) { Logger.LogWarning(ex, "卸载 {ServiceName} 时取消 ConVar 监听失败。", ServiceName); }

        try { OnDisable(); }
        catch (Exception ex) { Logger.LogError(ex, "卸载 {ServiceName} 时停用修复失败。", ServiceName); }

        try { OnUninstall(); }
        catch (Exception ex) { Logger.LogError(ex, "卸载 {ServiceName} 时清理资源失败。", ServiceName); }

        EnableConVar = null;

        if (logUninstalled && wasInstalled)
            Logger.LogInformation("{ServiceName} 已卸载。", ServiceName);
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

        var previous = Enabled;
        try
        {
            if (newValue)
            {
                OnEnable();
                Enabled = true;
            }
            else
            {
                Enabled = false;
                OnDisable();
            }

            Logger.LogInformation("{ServiceName} 开关切换为 {Enabled}", ServiceName, Enabled);
        }
        catch (Exception ex)
        {
            Enabled = previous;
            try
            {
                if (!previous)
                    OnDisable();
            }
            catch { }

            if (EnableConVar is not null && EnableConVar.Value != previous)
            {
                try { EnableConVar.Value = previous; }
                catch (Exception rollbackEx)
                {
                    Logger.LogWarning(rollbackEx, "{ServiceName} 回滚 ConVar 失败。", ServiceName);
                }
            }

            Logger.LogError(ex, "{ServiceName} 切换开关失败，已回滚为 {Enabled}。", ServiceName, previous);
        }
    }
}
