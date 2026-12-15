namespace Redline.Core.Fans;

/// <summary>What the engine should do with the fans this tick.</summary>
public abstract record FanCommand
{
    public sealed record SetPercent(int Pct) : FanCommand;
    /// <summary>Give control back to the card (its own default fan behaviour).</summary>
    public sealed record Auto : FanCommand;
    public sealed record Keep : FanCommand;
}

/// <summary>
/// Runs a fan curve with smoothing and the optional zero-RPM hand-off. Safety: the speed it asks for is never below
/// what the curve says for the current temperature; smoothing only delays slowing down. Hand-off gives control to the
/// card's own firmware, which is always safe.
/// </summary>
public sealed class FanController
{
    /// <summary>Degrees above the hand-off point before Redline takes the fans back (avoids flapping).</summary>
    public const int ResumeMarginC = 3;

    int? _lastPct;
    double _anchorTemp;
    bool _handedOff;

    public bool HandedOff => _handedOff;
    public int? LastPct => _lastPct;

    public void Reset() { _lastPct = null; _handedOff = false; }

    public FanCommand Step(double tempC, FanCurve curve)
    {
        if (curve.ZeroRpmBelowC is { } z)
        {
            if (_handedOff)
            {
                if (tempC < z + ResumeMarginC) return new FanCommand.Keep();
                _handedOff = false;
            }
            else if (tempC < z)
            {
                _handedOff = true;
                _lastPct = null;
                return new FanCommand.Auto();
            }
        }
        else if (_handedOff)
        {
            _handedOff = false;
        }

        var target = curve.Evaluate(tempC);
        var h = Math.Clamp(curve.HysteresisC, 0, FanCurve.MaxHysteresisC);
        if (_lastPct is not { } last || target >= last || h == 0 || tempC <= _anchorTemp - h)
        {
            _lastPct = target;
            _anchorTemp = tempC;
            return new FanCommand.SetPercent(target);
        }
        return new FanCommand.SetPercent(last);   // cooling, but not by enough yet: hold (always ≥ the curve)
    }
}

/// <summary>
/// Notices fans reporting 0 RPM while Redline is asking them to spin and the card is warm, e.g. a stuck fan or a
/// driver that ignored the request. The engine then hands the fans back to the card.
/// </summary>
public sealed class FanWatchdog(int minTempC = 60, int samples = 5)
{
    int _count;

    public void Reset() => _count = 0;

    /// <returns>True when the fans should be handed back to the card.</returns>
    public bool Observe(double tempC, double? fanRpm, int? commandedPct)
    {
        if (fanRpm is not { } rpm || commandedPct is not { } cmd || cmd < 30 || tempC < minTempC || rpm > 0) { _count = 0; return false; }
        if (++_count < samples) return false;
        _count = 0;
        return true;
    }
}
