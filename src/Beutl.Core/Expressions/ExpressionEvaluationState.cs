using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl;

// Keep the expression and its diagnostics together so in-flight evaluations cannot
// change the error or logging state of a later assignment.
internal sealed class ExpressionEvaluationState<T>(IExpression<T> expression)
{
    private string? _error;
    private int _reported;

    public IExpression<T> Expression { get; } = expression;

    public string? Error => Volatile.Read(ref _error);

    // A property already being evaluated in the context is in a cycle, so it gives its default value.
    public bool TryEvaluate<TProperty>(
        TProperty property, EvaluationContext context, CoreObject? owner, string? name,
        ref PropertyLookup? lookup, Func<TProperty, T, T> coerce, out T value)
        where TProperty : class, IProperty<T>
    {
        lookup ??= new PropertyLookup(
            (owner as IHierarchical)?.FindHierarchicalRoot() as ICoreObject ?? BeutlApplication.Current,
            owner as IHierarchical);

        // A context carrying shared state was built by an outer expression evaluation (bounds
        // measurement clones the composition context), so nested evaluations keep its stacks and
        // cycles crossing the resource boundary terminate instead of restarting empty.
        ExpressionEvaluationSharedState sharedState =
            (context as ExpressionContext)?.SharedState
            ?? context.SharedEvaluationState
            ?? new ExpressionEvaluationSharedState();
        if (sharedState.Properties.Contains(property))
        {
            value = property.DefaultValue;
            return true;
        }

        ExpressionContext expressionContext;
        if (context is ExpressionContext ec)
        {
            expressionContext = ec;
        }
        else
        {
            expressionContext = new ExpressionContext(context.Time, property, lookup, sharedState)
            {
                PreviewTimeRange = context.PreviewTimeRange,
                OriginContext = context
            };
        }

        IProperty previousProperty = expressionContext.CurrentProperty;
        expressionContext.CurrentProperty = property;
        expressionContext.BeginEvaluation(property);
        try
        {
            T result = RequireFinite(Expression.Evaluate(expressionContext));
            ClearError();
            value = coerce(property, result);
            return true;
        }
        catch (ExpressionException ex)
        {
            ReportFailure(name, owner, ex);
            value = default!;
            return false;
        }
        finally
        {
            expressionContext.EndEvaluation(property);
            expressionContext.CurrentProperty = previousProperty;
        }
    }

    private void ClearError() => Volatile.Write(ref _error, null);

    // A script can return NaN or infinity without throwing, as a division by zero does. Neither is a value a
    // property can mean, and a range validator would turn infinity into a bound that looks valid.
    public static T RequireFinite(T value)
    {
        if (value is float single && !float.IsFinite(single) || value is double number && !double.IsFinite(number))
        {
            throw new ExpressionException($"The expression returned {value}, which is not a finite number.");
        }

        return value;
    }

    private void ReportFailure(string? propertyName, CoreObject? owner, ExpressionException exception)
    {
        Volatile.Write(ref _error, exception.Message);
        if (Interlocked.Exchange(ref _reported, 1) == 0)
        {
            Log.CreateLogger("PropertyExpression").LogWarning(exception,
                "Expression for {OwnerType} ({OwnerId}).{PropertyName} failed; using the animation or current value.",
                owner?.GetType().Name, owner?.Id.Value, propertyName);
        }
    }
}
