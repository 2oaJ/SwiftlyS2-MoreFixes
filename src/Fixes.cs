using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Plugins;
using ZombiEden.CS2.SwiftlyS2.Fixes.Impl;
using ZombiEden.CS2.SwiftlyS2.Fixes.Impl.Mapping;
using ZombiEden.CS2.SwiftlyS2.Fixes.Interface;

namespace ZombiEden.CS2.SwiftlyS2.Fixes
{
    [PluginMetadata(
        Id = "ZombiEden.CS2.SwiftlyS2.Fixes",
        Name = "ZombiEden Fixes",
        Author = "ZombiEden",
        Version = "1.1.8",
        Description = "僵尸乐园 Fixes",
        Website = "https://zombieden.cn"
    )]
    public partial class Fixes(ISwiftlyCore core) : BasePlugin(core)
    {
        private readonly List<IGameFixService> _fixServices = [];
        private ServiceProvider? _serviceProvider;

        public override void Load(bool hotReload)
        {
            var services = new ServiceCollection();
            services.AddSwiftly(Core);

            GameFunctions.Setup(Core);
            Extensions.Setup(Core);

            var factories = new List<(string Name, Func<IServiceProvider, IGameFixService> Factory)>();

            AddFixService<ServerMovementUnlockPatchService>(services, factories);
            AddFixService<FixWaterFloorJumpPatchService>(services, factories);
            AddFixService<StripFixService>(services, factories);
            AddFixService<TriggerPushTouchFixService>(services, factories);
            AddFixService<GravityTouchFixService>(services, factories);
            AddFixService<SubtickDisableService>(services, factories);
            AddFixService<GameUIFixService>(services, factories);
            AddFixService<BlockParticleMsgsFixService>(services, factories);
            AddFixService<TeleportBorkenFixService>(services, factories);
            AddFixService<ShufflePlayerPhysicsSimFixService>(services, factories);
            AddFixService<PointViewControlFixService>(services, factories);
            AddFixService<SteamIDFilterFixService>(services, factories);
            AddFixService<BeamFixService>(services, factories);
            AddFixService<MathCounterFixService>(services, factories);
            AddFixService<ScriptListenerService>(services, factories);

            // ZE/TTT 新增原生修复服务
            AddFixService<IDamageFixService, DamageFixService>(services, factories);
            AddFixService<ISocialMuteClearFixService, SocialMuteClearFixService>(services, factories);
            AddFixService<IMapMigrationsFixService, MapMigrationsFixService>(services, factories);
            AddFixService<INoBlockFixService, NoBlockFixService>(services, factories);
            AddFixService<ICustomIOFixService, CustomIOFixService>(services, factories);
            AddFixService<IUseOpensBuyMenuFixService, UseOpensBuyMenuFixService>(services, factories);

            _serviceProvider = services.BuildServiceProvider();

            foreach (var (name, factory) in factories)
            {
                IGameFixService? service = null;
                try
                {
                    service = factory(_serviceProvider);
                    service.Install();
                    _fixServices.Add(service);
                }
                catch (Exception ex)
                {
                    if (service is not null)
                    {
                        try
                        {
                            service.Uninstall();
                        }
                        catch (Exception cleanupEx)
                        {
                            Core.Logger.LogError(cleanupEx, "安装失败后清理 {RegistrationName} 异常。", name);
                        }
                    }

                    Core.Logger.LogError(ex, "安装 {RegistrationName} 失败。", name);
                }
            }
        }

        public override void Unload()
        {
            for (int i = _fixServices.Count - 1; i >= 0; i--)
            {
                var service = _fixServices[i];
                try
                {
                    service.Uninstall();
                }
                catch (Exception ex)
                {
                    Core.Logger.LogError(ex, "卸载 {ServiceName} 失败。", service.ServiceName);
                }
            }

            _fixServices.Clear();
            _serviceProvider?.Dispose();
            _serviceProvider = null;
        }

        private static void AddFixService<TImplementation>(
            IServiceCollection services,
            ICollection<(string Name, Func<IServiceProvider, IGameFixService> Factory)> factories)
            where TImplementation : class, IGameFixService
        {
            services.AddSingleton<TImplementation>();
            factories.Add((typeof(TImplementation).Name, static sp => sp.GetRequiredService<TImplementation>()));
        }

        private static void AddFixService<TService, TImplementation>(
            IServiceCollection services,
            ICollection<(string Name, Func<IServiceProvider, IGameFixService> Factory)> factories)
            where TService : class, IGameFixService
            where TImplementation : class, TService
        {
            services.AddSingleton<TService, TImplementation>();
            factories.Add((typeof(TImplementation).Name, static sp => sp.GetRequiredService<TService>()));
        }
    }
}
