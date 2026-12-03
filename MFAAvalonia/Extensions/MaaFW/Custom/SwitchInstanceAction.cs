using MaaFramework.Binding;
using MaaFramework.Binding.Custom;
using MFAAvalonia.Helper;
using MFAAvalonia.Helper.ValueType;
using MFAAvalonia.ViewModels.Other;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace MFAAvalonia.Extensions.MaaFW.Custom;

/// <summary>
/// 特殊任务「切换实例」：停止当前实例任务，切换到目标实例（可为自己），重新连接模拟器并启动目标队列。
/// 目标实例通过 custom_action_param 的 target_instance 指定（实例名或 ID）。
/// </summary>
public class SwitchInstanceAction : IMaaCustomAction
{
    /// <summary>全局单飞行标志：同一时刻只允许一次切换，避免多个实例同时触发接力。</summary>
    private static int _switching;

    /// <summary>当前 action 所属实例（运行本任务的那个实例）。</summary>
    private readonly MaaProcessor _owner;

    public string Name { get; set; } = nameof(SwitchInstanceAction);

    public SwitchInstanceAction(MaaProcessor owner) => _owner = owner;

    public bool Run<T>(T context, in RunArgs args, in RunResults results) where T : IMaaContext
    {
        var acquired = false;
        try
        {
            var json = ActionParamHelper.Parse(args.ActionParam);
            var target = (string?)json["target_instance"] ?? string.Empty;

            var targetId = MaaProcessorManager.Instance.ResolveInstanceId(target);
            if (targetId == null)
            {
                Fail($"目标实例不存在：{target}");
                return false;
            }

            // 单飞行：已在切换中则拒绝本次请求。
            if (Interlocked.CompareExchange(ref _switching, 1, 0) != 0)
            {
                Fail("已有切换实例正在进行，本次请求已忽略");
                return false;
            }
            acquired = true;

            LoggerHelper.Info($"[SwitchInstanceAction] 切换实例：{_owner.InstanceId} -> {targetId}");

            MaaProcessor.BeginHandoff();
            var stopped = _owner.StopAndWaitAsync(cancelBeforeReturning: true);
            // Return from the native action before the old Tasker is awaited.
            _ = SwitchAsync(stopped, targetId);
            return true;
        }
        catch (Exception e)
        {
            if (acquired)
            {
                MaaProcessor.EndHandoff();
                Interlocked.Exchange(ref _switching, 0);
            }
            LoggerHelper.Error($"[SwitchInstanceAction] Error: {e.Message}");
            return false;
        }
    }

    private static async Task SwitchAsync(Task<bool> stopped, string targetId)
    {
        try
        {
            if (!await stopped.WaitAsync(TimeSpan.FromSeconds(15)))
            {
                LoggerHelper.Warning("[SwitchInstanceAction] 当前实例未停止，放弃切换");
                return;
            }

            await DispatcherHelper.RunOnMainThreadAsync(() =>
            {
                var manager = MaaProcessorManager.Instance;
                manager.EnsureInstanceLoaded(targetId);
                if (!manager.TryGetInstance(targetId, out var target))
                {
                    LoggerHelper.Warning($"[SwitchInstanceAction] 目标实例加载失败：{targetId}");
                    return;
                }

                Instances.InstanceTabBarViewModel.SwitchToInstanceById(targetId);
                if (!target.StartWithReconnect())
                    LoggerHelper.Info($"[SwitchInstanceAction] 目标实例 {targetId} 已被占用，已跳过启动");
            });
        }
        catch (TimeoutException)
        {
            LoggerHelper.Warning("[SwitchInstanceAction] 等待当前实例停止超时，放弃切换");
        }
        catch (Exception ex)
        {
            LoggerHelper.Error($"[SwitchInstanceAction] 切换失败：{ex.Message}");
        }
        finally
        {
            MaaProcessor.EndHandoff();
            Interlocked.Exchange(ref _switching, 0);
        }
    }

    private void Fail(string message)
    {
        LoggerHelper.Error($"[SwitchInstanceAction] {message}");
        _owner.AddLog($"[切换实例] {message}");
    }
}
