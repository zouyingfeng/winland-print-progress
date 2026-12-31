using System.Diagnostics;
using Microsoft.UI.Xaml.Media;

namespace PrintProgress;

/// <summary>
/// 逐帧属性动画的进度驱动（0→1 / 1→0）。思路同 WinLand 官方样例的 PluginMotion.MorphProgress：
/// 只在动画运行期间订阅 CompositionTarget.Rendering，反向时从当前值接着走，不做 Storyboard 属性路径动画
/// （插件程序集里属性路径动画解析不出类型信息，会在 tick 里抛 COMException）。
/// </summary>
internal sealed class MorphProgress
{
    private readonly Action<double> _apply;
    private readonly Stopwatch _clock = new();
    private double _from;
    private double _target;
    private double _milliseconds;
    private bool _running;

    public MorphProgress(Action<double> apply) => _apply = apply;

    public double Value { get; private set; }

    public void To(double target, TimeSpan duration)
    {
        Stop();
        _from = Value;
        _target = target;
        _milliseconds = Math.Max(1, duration.TotalMilliseconds * Math.Max(0.25, Math.Abs(target - Value)));

        if (Math.Abs(target - Value) < 0.001)
        {
            Value = target;
            _apply(Value);
            return;
        }

        _running = true;
        _clock.Restart();
        CompositionTarget.Rendering += OnRendering;
    }

    public void Stop()
    {
        if (!_running) return;
        CompositionTarget.Rendering -= OnRendering;
        _clock.Stop();
        _running = false;
    }

    /// <summary>立刻停在指定进度（不播放动画），用于内容收起后的复位。</summary>
    public void Snap(double value)
    {
        Stop();
        Value = value;
        _apply(value);
    }

    private void OnRendering(object? sender, object e)
    {
        var t = Math.Clamp(_clock.Elapsed.TotalMilliseconds / _milliseconds, 0, 1);
        Value = _from + (_target - _from) * (1 - Math.Pow(1 - t, 3));
        _apply(Value);
        if (t >= 1) Stop();
    }
}
