using System.Text.Json.Serialization.Metadata;

namespace CodeNinja.Jev;

/// <summary>
///     A point's reading of Jev's answers: the decided value and the confidence compared against the threshold.
///     A noul-only point maps the probability to a confidence itself.
/// </summary>
public sealed record JevInterpretation<TResult>(TResult Value, double Confidence);

/// <summary>
///     One Jev decision point: a deterministic state filter producing one batched request, a threshold
///     (<c>jev.&lt;point&gt;.threshold</c>, default <see cref="DefaultThreshold" />), an interpretation and a typed fallback.
///     Run it through <see cref="JevDecisions.RunAsync{TInput,TResult}" />.
/// </summary>
public abstract class JevDecisionPoint<TInput, TResult>
{
    protected JevDecisionPoint(JevPoint point)
    {
        if (!Enum.IsDefined(point))
        {
            throw new ArgumentOutOfRangeException(nameof(point), point, "Unknown Jev decision point.");
        }

        Point = point;
    }

    public JevPoint Point { get; }

    public string Name => Point.Name();

    /// <summary>Threshold used when <c>jev.&lt;point&gt;.threshold</c> is unset.</summary>
    public virtual double DefaultThreshold => 0.7;

    /// <summary>
    ///     The metadata the <c>jev</c> diagnostics event writes a chosen value with: for a value of the point's own type, its
    ///     component's metadata under <see cref="DiagnosticFields.OptionsWith" />. Null for a BCL value (a string or a
    ///     boolean), which needs none. Abstract, so a new point states which it is.
    /// </summary>
    public abstract JsonTypeInfo<TResult>? ChosenTypeInfo { get; }

    /// <summary>The deterministic state filter: same input, same request.</summary>
    public abstract JevRequest BuildRequest(TInput input);

    /// <summary>The value used whenever Jev is unavailable, fails or is not confident enough.</summary>
    public abstract TResult Fallback(TInput input);

    /// <summary>Maps Jev's answers to a value and confidence; null means fall back.</summary>
    public abstract JevInterpretation<TResult>? Interpret(TInput input, JevResult result);
}
