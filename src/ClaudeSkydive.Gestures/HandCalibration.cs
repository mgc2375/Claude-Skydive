namespace ClaudeSkydive.Gestures;

/// <summary>What to show while calibrating. Step counts from 1; Done comes once, at the end.</summary>
public sealed record CalibrationStatus(int Step, int Of, string Title, string Say, double Progress, bool Hand, bool Done = false);

/// <summary>
/// You do each gesture, it measures yours: how much your hand wobbles, how far you sweep, how close your
/// fingers get in a pinch and how folded your fist is. Feed it every camera frame; time only runs while
/// a hand is in view. A step that did not show what was asked is asked again, then left as it was.
/// </summary>
public sealed class HandCalibration
{
    private sealed record Step(string Title, string Say, double Seconds, Func<bool> Finish);

    private const double LeadIn = 1.5;
    private const int Tries = 3;
    private readonly (double X0, double Y0, double X1, double Y1) _box;
    private readonly bool _mirror;
    private readonly List<Step> _steps;
    private readonly List<(HandFeatures F, double T)> _seen = new();
    private readonly HandProfile _result;
    private int _step, _try;
    private double _clock;
    private DateTime? _last;
    private double _relaxedPinch = double.MaxValue, _relaxedMiddle = double.MaxValue, _openFingers;
    private readonly List<string> _kept = new();

    public HandProfile Result => _result;
    public bool Done => _step >= _steps.Count;
    /// <summary>Steps that could not be measured (their old values stay).</summary>
    public IReadOnlyList<string> Skipped => _kept;

    /// <param name="start">The person's current profile: their speed settings are kept.</param>
    public HandCalibration(HandProfile start, (double X0, double Y0, double X1, double Y1)? box = null, bool mirror = true)
    {
        _box = box ?? new GestureRecognizer().Active;
        _mirror = mirror;
        _result = new HandProfile
        {
            Speed = start.Speed, Acceleration = start.Acceleration, Steadiness = start.Steadiness, ScrollSpeed = start.ScrollSpeed,
            Noise = start.Noise, Reach = start.Reach, HandSize = start.HandSize, PinchOn = start.PinchOn, PinchOff = start.PinchOff,
            RightPinchOn = start.RightPinchOn, FingerUp = start.FingerUp, FingerFold = start.FingerFold,
        };
        _steps = new()
        {
            new("Hold still", "Open hand, fingers straight, where it is comfortable. Hold it still.", 3, Still),
            new("Sweep", "Move your open hand left and right as far as is comfortable, a few times.", 6, Sweep),
            new("Click", "Pinch thumb and index finger, then open wide. Repeat slowly, 4 or 5 times.", 7, Pinch),
            new("Right click", "Same again with thumb and middle finger.", 7, RightPinch),
            new("Fist", "Make a fist and hold it.", 3, Fist),
        };
    }

    public CalibrationStatus Next(Hand? hand, int width, int height, DateTime now)
    {
        // Time runs only while the hand is seen, and a stall never counts as more than a tenth of a second.
        var dt = _last is { } l ? Math.Clamp((now - l).TotalSeconds, 0, 0.1) : 0;
        _last = now;
        if (Done) return new(_steps.Count, _steps.Count, "Done", Summary(), 1, hand is not null, true);
        var step = _steps[_step];
        if (hand is not null)
        {
            _clock += dt;
            if (_clock >= LeadIn) _seen.Add((HandFeatures.From(hand, width, height, _mirror), (now - DateTime.UnixEpoch).TotalSeconds));
            if (_clock >= LeadIn + step.Seconds)
            {
                var ok = _seen.Count >= 15 && step.Finish();
                if (!ok && ++_try < Tries) { }
                else
                {
                    if (!ok) _kept.Add(step.Title);
                    _step++;
                    _try = 0;
                }
                _seen.Clear();
                _clock = 0;
                if (Done) return new(_steps.Count, _steps.Count, "Done", Summary(), 1, true, true);
                step = _steps[_step];
            }
        }
        return new(_step + 1, _steps.Count, step.Title, (_try > 0 ? "Didn't catch that, once more. " : "") + step.Say,
            Math.Clamp((_clock - LeadIn) / step.Seconds, 0, 1), hand is not null);
    }

    private string Summary() => _kept.Count == 0 ? "Calibrated to your hand." : $"Calibrated, except: {string.Join(", ", _kept)} (left as before).";

    private static double Percentile(IEnumerable<double> values, double q)
    {
        var v = values.OrderBy(x => x).ToList();
        return v[(int)Math.Round(q * (v.Count - 1))];
    }

    private double BoxX(HandFeatures f) => (f.X - _box.X0) / (_box.X1 - _box.X0);
    private double BoxY(HandFeatures f) => (f.Y - _box.Y0) / (_box.Y1 - _box.Y0);

    private bool Still()
    {
        // Wobble as the pointer would see it: smoothed, with slow drift of the arm taken out.
        OneEuro fx = GestureRecognizer.SweepFilter(_result.Steadiness), fy = GestureRecognizer.SweepFilter(_result.Steadiness);
        double Spread(Func<HandFeatures, double> pick, OneEuro filter)
        {
            var pts = _seen.Select(s => (s.T, V: filter.Filter(pick(s.F), DateTime.UnixEpoch.AddSeconds(s.T)))).Skip(5).ToList();
            double mt = pts.Average(p => p.T), mv = pts.Average(p => p.V);
            var slope = pts.Sum(p => (p.T - mt) * (p.V - mv)) / Math.Max(1e-9, pts.Sum(p => (p.T - mt) * (p.T - mt)));
            return pts.Average(p => Math.Pow(p.V - mv - slope * (p.T - mt), 2));
        }
        var noise = Math.Sqrt(Spread(BoxX, fx) + Spread(BoxY, fy));
        var open = Percentile(_seen.Select(s => s.F.Fingers.Min()), 0.2);
        if (noise > 0.03 || open < 1.1) return false; // it was moving, or not an open hand
        _result.Noise = Math.Max(noise, 1e-4);
        _result.HandSize = Percentile(_seen.Select(s => s.F.Size), 0.5);
        _openFingers = open;
        Relaxed();
        return true;
    }

    private bool Sweep()
    {
        var reach = Percentile(_seen.Select(s => BoxX(s.F)), 0.95) - Percentile(_seen.Select(s => BoxX(s.F)), 0.05);
        if (reach < 0.2) return false;
        _result.Reach = Math.Clamp(reach, 0.3, 1.6);
        Relaxed();
        return true;
    }

    /// <summary>How close the fingers come when no click is meant: the click must need closer than that.</summary>
    private void Relaxed()
    {
        _relaxedPinch = Math.Min(_relaxedPinch, Percentile(_seen.Select(s => s.F.PinchIndex), 0.05));
        _relaxedMiddle = Math.Min(_relaxedMiddle, Percentile(_seen.Select(s => s.F.PinchMiddle), 0.05));
    }

    private bool Pinch()
    {
        double closed = Percentile(_seen.Select(s => s.F.PinchIndex), 0.1), open = Percentile(_seen.Select(s => s.F.PinchIndex), 0.85);
        if (open - closed < 0.25) return false;
        var on = Math.Min(closed + 0.35 * (open - closed), 0.8 * _relaxedPinch);
        if (on <= closed) return false; // a click would look like the hand at rest
        _result.PinchOn = Math.Clamp(on, 0.12, 0.5);
        _result.PinchOff = Math.Max(_result.PinchOn + 0.1, Math.Min(closed + 0.6 * (open - closed), 0.8));
        return true;
    }

    private bool RightPinch()
    {
        double closed = Percentile(_seen.Select(s => s.F.PinchMiddle), 0.1), open = Percentile(_seen.Select(s => s.F.PinchMiddle), 0.85);
        if (open - closed < 0.25) return false;
        var on = Math.Min(closed + 0.3 * (open - closed), 0.75 * _relaxedMiddle);
        if (on <= closed) return false;
        _result.RightPinchOn = Math.Clamp(on, 0.1, 0.4);
        return true;
    }

    private bool Fist()
    {
        var folded = Percentile(_seen.Select(s => s.F.Fingers.Max()), 0.8);
        var open = _openFingers > 0 ? _openFingers : 1.3;
        if (open - folded < 0.15) return false;
        _result.FingerUp = folded + 0.55 * (open - folded);
        // The emergency stop asks for a real fist: a relaxed, half-curled hand is neither open nor a fist.
        _result.FingerFold = folded + 0.3 * (open - folded);
        return true;
    }
}
