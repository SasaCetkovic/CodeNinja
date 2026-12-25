using System.Text.Json;

namespace CodeNinja.Decisions;

// Noul answers provide only a probability, so the point must derive confidence from it.
public sealed record DecisionInterpretation<TResult>(TResult Value, double Confidence);

public abstract class DecisionPoint<TInput, TResult>
{
    protected DecisionPoint(DecisionPointId point)
    {
        if (!Enum.IsDefined(point))
        {
            throw new ArgumentOutOfRangeException(nameof(point), point, "Unknown decision point.");
        }

        Point = point;
    }

    public DecisionPointId Point { get; }

    public string Name => Point.Name();

    public virtual double DefaultThreshold => 0.7;

    // Only the point knows how to serialize its result for diagnostics.
    public abstract JsonElement? FormatChosen(TResult value);

    public abstract DecisionRequest BuildRequest(TInput input);

    public abstract TResult Fallback(TInput input);

    // Composite decisions may need to reject individual answers before the runner checks overall confidence.
    public abstract DecisionInterpretation<TResult>? Interpret(TInput input, DecisionResult result, double threshold);
}
