namespace SnapClip.Core.Logic;

/// <summary>
/// 纯函数化双击修饰键状态机（支持双击 Alt / Ctrl / Shift，按下 Alt+1 / Alt+2 等组合键或鼠标点击时自动作废，零误触）
/// </summary>
public sealed class DoubleTapDetector
{
    private bool _isTargetDown;
    private bool _wasDirtyDuringPress;
    private double _tapDownSec;
    private double _lastReleaseSec;

    public void Reset()
    {
        _isTargetDown = false;
        _wasDirtyDuringPress = false;
        _tapDownSec = 0;
        _lastReleaseSec = 0;
    }

    public bool Feed(bool isInterruptingInput, Models.KeyModifiers activeModifiers, Models.KeyModifiers targetFlag, double timestampSec)
    {
        if (targetFlag == Models.KeyModifiers.None)
        {
            Reset();
            return false;
        }

        if (isInterruptingInput)
        {
            _lastReleaseSec = 0;
            if (_isTargetDown)
                _wasDirtyDuringPress = true;
            return false;
        }

        var active = activeModifiers & (Models.KeyModifiers.Alt | Models.KeyModifiers.Control | Models.KeyModifiers.Shift | Models.KeyModifiers.Win);

        if (active == targetFlag)
        {
            if (!_isTargetDown)
            {
                _isTargetDown = true;
                _wasDirtyDuringPress = false;
                _tapDownSec = timestampSec;
            }
            return false;
        }

        if (active == Models.KeyModifiers.None)
        {
            if (_isTargetDown)
            {
                _isTargetDown = false;
                double pressDuration = timestampSec - _tapDownSec;
                if (!_wasDirtyDuringPress && pressDuration < 0.35)
                {
                    if (_lastReleaseSec > 0 && (timestampSec - _lastReleaseSec) < 0.42)
                    {
                        _lastReleaseSec = 0;
                        return true;
                    }
                    _lastReleaseSec = timestampSec;
                }
                else
                {
                    _lastReleaseSec = 0;
                }
            }
            return false;
        }

        _wasDirtyDuringPress = true;
        _lastReleaseSec = 0;
        return false;
    }
}
