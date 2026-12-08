using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Natives;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl;

/// <summary>
/// 原地打乱物理 touching list 中仍在 touching 的处理顺序，规避固定排序导致的碰撞/挤压偏置。
/// </summary>
public unsafe sealed class ShufflePlayerPhysicsSimFixService(
    ISwiftlyCore core,
    ILogger<ShufflePlayerPhysicsSimFixService> logger)
    : ToggleableGameFixServiceBase(core, logger)
{
    private delegate void CVPhys2World_GetTouchingListDelegate(nint world, CUtlVector<TouchLinked>* list, bool unknown);

    private const int UntouchFlag = 0x10;

    private readonly ManagedDetour<CVPhys2World_GetTouchingListDelegate> _detour = new();
    private TouchLinked[] _untouchScratch = [];
    private uint _randomState = (uint)Environment.TickCount;
    private bool _callbackFailureLogged;

    public override string ServiceName => "ShufflePlayerPhysicsSimFix";
    protected override string ConVarName => "sw_shuffle_player_physics_sim";
    protected override string ConVarDescription => "启用物理 touching list 随机排序，规避玩家碰撞/挤压处理偏置";

    protected override void OnInstall()
    {
        if (Unsafe.SizeOf<TouchLinked>() != 256 ||
            Marshal.OffsetOf<TouchLinked>(nameof(TouchLinked.TouchFlags)).ToInt32() != 0 ||
            Marshal.OffsetOf<TouchLinked>(nameof(TouchLinked.SourceHandle)).ToInt32() != 24 ||
            Marshal.OffsetOf<TouchLinked>(nameof(TouchLinked.TargetHandle)).ToInt32() != 28)
        {
            throw new InvalidOperationException($"TouchLinked 内存布局不匹配（Size={Unsafe.SizeOf<TouchLinked>()}）。");
        }
    }

    protected override void OnEnable()
    {
        _callbackFailureLogged = false;
        _detour.AttachByVTable(Core, "vphysics2", "CVPhys2World", "CVPhys2World::GetTouchingList", original =>
            (world, list, unknown) =>
            {
                original()(world, list, unknown);
                ShuffleTouchingList(list);
            });
    }

    protected override void OnDisable()
    {
        _callbackFailureLogged = false;
        _untouchScratch = [];
        _detour.Detach();
    }

    private void ShuffleTouchingList(CUtlVector<TouchLinked>* list)
    {
        try
        {
            if (list is null || list->Count <= 1 || list->Base == 0)
                return;

            var span = new Span<TouchLinked>((void*)list->Base, list->Count);

            // 先只读统计 touching 数量：<= 1 时不改动原列表顺序（保留单 Touch 与 End 的原序）
            int touchingCount = 0;
            for (int i = 0; i < span.Length; i++)
            {
                if (!span[i].IsUntouching)
                    touchingCount++;
            }

            if (touchingCount <= 1)
                return;

            int untouchCount = span.Length - touchingCount;
            if (untouchCount > 0)
            {
                if (_untouchScratch.Length < untouchCount)
                    Array.Resize(ref _untouchScratch, untouchCount);

                // 紧凑前移 touching 并按原相对顺序暂存 End，零 RemoveAll/AddToTail
                int writeTouch = 0;
                int writeUntouch = 0;
                for (int i = 0; i < span.Length; i++)
                {
                    if (span[i].IsUntouching)
                    {
                        _untouchScratch[writeUntouch++] = span[i];
                    }
                    else
                    {
                        if (i != writeTouch)
                            span[writeTouch] = span[i];
                        writeTouch++;
                    }
                }

                _untouchScratch.AsSpan(0, untouchCount).CopyTo(span[touchingCount..]);
            }

            // 对 [0, touchingCount) 原地 Fisher-Yates 洗牌
            for (int i = touchingCount - 1; i > 0; i--)
            {
                int j = (int)(NextRandom() % (uint)(i + 1));
                if (i != j)
                    (span[i], span[j]) = (span[j], span[i]);
            }
        }
        catch (Exception ex)
        {
            if (_callbackFailureLogged)
                return;

            _callbackFailureLogged = true;
            Logger.LogError(ex, "{ServiceName} 处理 touching list 时发生异常，后续同类异常不再逐帧记录。", ServiceName);
        }
    }

    private uint NextRandom()
    {
        uint value = _randomState == 0 ? 0x9E3779B9u : _randomState;
        value ^= value << 13;
        value ^= value >> 17;
        value ^= value << 5;
        _randomState = value;
        return value;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct TouchLinked
    {
        [FieldOffset(0)]
        public uint TouchFlags;

        [FieldOffset(24)]
        public int SourceHandle;

        [FieldOffset(28)]
        public int TargetHandle;

        public readonly bool IsUntouching => (TouchFlags & UntouchFlag) != 0;
    }
}
