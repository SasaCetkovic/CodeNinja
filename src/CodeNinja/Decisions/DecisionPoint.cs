using System.Text.Json;

namespace CodeNinja.Decisions;

/// <summary>
///     A point's reading of the engine's answers: the decided value and the confidence compared against the threshold.
///     A noul-only point maps the probability to a confidence itself.
/// </summary>
public sealed record DecisionInterpretation<TResult>(TResult Value, double Confidence);

/// <summary>
///     One decision point: a deterministic state filter producing one batched request, a threshold
///     (<c>jev.&lt;point&gt;.threshold</c>, default <see cref="DefaultThreshold" />), an interpretation and a typed fallback.
///     Run it through <see cref="IDecisionRunner.RunAsync{TInput,TResult}" />.
/// </summary>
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

    /// <summary>Threshold used when <c>jev.&lt;point&gt;.threshold</c> is unset.</summary>
    public virtual double DefaultThreshold => 0.7;

    /// <summary>
    ///     Formats a chosen <typeparamref name="TResult" /> value into the typed JSON written to the <c>jev</c>
    ///     diagnostics event (null when no value was chosen). Abstract, so every point owns its typed serialization.
    /// </summary>
    public abstract JsonElement? FormatChosen(TResult value);

    /// <summary>The deterministic state filter: same input, same request.</summary>
    public abstract DecisionRequest BuildRequest(TInput input);

    /// <summary>The value used whenever the engine is unavailable, fails or is not confident enough.</summary>
    public abstract TResult Fallback(TInput input);

    /// <summary>
    ///     Maps the engine's answers to a value and confidence; null means fall back. <paramref name="threshold" /> is the
    ///     point's threshold, which the runner compares the confidence against; a point that combines parts uses it to keep
    ///     only the confident ones.
    /// </summary>
    public abstract DecisionInterpretation<TResult>? Interpret(TInput input, DecisionResult result, double threshold);
}
