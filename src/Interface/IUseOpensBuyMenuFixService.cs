namespace ZombiEden.CS2.SwiftlyS2.Fixes.Interface;

/// <summary>
/// 强制拦截玩家按 E（+use）在购买区内打开原版购买菜单的服务。
/// 彻底屏蔽客户端 cl_use_opens_buy_menu=1，同时保留按 E 交互与按 B 打开购买/军火菜单。
/// </summary>
public interface IUseOpensBuyMenuFixService : IGameFixService
{
}
