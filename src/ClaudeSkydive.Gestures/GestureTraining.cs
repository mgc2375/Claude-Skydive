namespace ClaudeSkydive.Gestures;

/// <summary>What to show while training. Recording is true while examples are being taken.</summary>
public sealed record TrainingStatus(string Gesture, bool Recording, double Progress, int Done, int Of, IReadOnlyDictionary<string, int> Reps, bool Again, bool Finished);

/// <summary>
/// The guided run: every gesture several times, in a different order each round, so the model learns how
/// yours vary rather than one frozen pose. Time only runs while a hand is in view. At the end each repetition
/// is checked against the others, and the ones that do not match are asked for again.
/// </summary>
public sealed class GestureTraining
{
    public const int Rounds = 4;
    private const double Record = 1.5;
    private const int MaxAgain = 8;
    private const int MinFrames = 12;

    private readonly List<string> _plan = new();
    private readonly List<GestureSample> _samples = new();
    private readonly List<float[]> _now = new();
    private readonly Random _order = new(11);
    private readonly int _first = GestureModel.Labels.Length;
    private int _rep, _again;
    private double _clock;
    private DateTime? _last;

    public GestureModel? Result { get; private set; }

    public GestureTraining()
    {
        _plan.AddRange(GestureModel.Labels);
        for (var r = 1; r < Rounds; r++)
        {
            string[] round;
            do round = GestureModel.Labels.OrderBy(_ => _order.Next()).ToArray(); while (round[0] == _plan[^1]);
            _plan.AddRange(round);
        }
    }

    public TrainingStatus Next(Hand? hand, DateTime now)
    {
        var dt = _last is { } l ? Math.Clamp((now - l).TotalSeconds, 0, 0.1) : 0;
        _last = now;
        if (Result is not null) return Status();
        if (hand is not null)
        {
            _clock += dt;
            if (_clock >= Lead) _now.Add(GestureModel.Shape(hand));
            if (_clock >= Lead + Record)
            {
                if (_now.Count >= MinFrames)
                {
                    _samples.AddRange(_now.Select(s => new GestureSample(_plan[_rep], _rep, s)));
                    _rep++;
                    if (_rep == _plan.Count) Check();
                }
                _now.Clear();
                _clock = 0;
            }
        }
        return Status();
    }

    /// <summary>Longer the first time, to read what is asked.</summary>
    private double Lead => _rep < _first ? 2.5 : 1.4;

    private void Check()
    {
        var model = new GestureModel(_samples);
        var odd = model.OddReps();
        if (odd.Count > 0 && _again < MaxAgain)
        {
            foreach (var rep in odd.Take(MaxAgain - _again))
            {
                _plan.Add(_plan[rep]);
                _samples.RemoveAll(s => s.Rep == rep);
                _again++;
            }
            return;
        }
        Result = model;
    }

    private TrainingStatus Status()
    {
        var reps = GestureModel.Labels.ToDictionary(l => l, l => _samples.Where(s => s.Label == l).Select(s => s.Rep).Distinct().Count());
        if (Result is not null) return new("", false, 1, _plan.Count, _plan.Count, reps, false, true);
        var recording = _clock >= Lead;
        return new(_plan[_rep], recording, recording ? Math.Min(1, (_clock - Lead) / Record) : _clock / Lead, _rep, _plan.Count, reps, _rep >= Rounds * _first, false);
    }
}
