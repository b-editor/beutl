using System.Runtime.CompilerServices;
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

        ExpressionContext expressionContext;
        bool created = false;
        if (context is ExpressionContext ec)
        {
            if (ec.IsEvaluating(property))
            {
                value = property.DefaultValue;
                return true;
            }

            expressionContext = ec;
        }
        else
        {
            expressionContext = new ExpressionContext(context.Time, property, lookup)
            {
                PreviewTimeRange = context.PreviewTimeRange,
                Substitution = context.Substitution,
                PropertyOverrides = context.PropertyOverrides
            };
            created = true;
        }

        IProperty previousProperty = expressionContext.CurrentProperty;
        expressionContext.CurrentProperty = property;
        expressionContext.BeginEvaluation(property);
        try
        {
            T result = RequireFinite(Expression.Evaluate(expressionContext));
            ClearError();
            value = coerce(property, result);
            if (created && EvaluationContext.IsStandInClockValue(value)
                && expressionContext.GetStandInClock(value) is { } clock)
            {
                context.SetStandInClock(value!, clock);
            }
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

    public bool TryAcceptValue<TProperty>(
        TProperty property, CoreObject? owner, string? name,
        T result, Func<TProperty, T, T> coerce, out T value)
        where TProperty : class, IProperty<T>
    {
        if (!IsFinite(result))
        {
            ReportFailure(name, owner, CreateNonFiniteException(result));
            value = default!;
            return false;
        }

        ClearError();
        value = coerce(property, result);
        return true;
    }

    private void ClearError() => Volatile.Write(ref _error, null);

    private static ExpressionException CreateNonFiniteException(T value)
        => new($"The expression returned {value}, which is not a finite number.");

    // A script can return NaN or infinity without throwing, as a division by zero does. Neither is a value a
    // property can mean, and a range validator would turn infinity into a bound that looks valid.
    public static T RequireFinite(T value)
    {
        if (!IsFinite(value))
            throw CreateNonFiniteException(value);

        return value;
    }

    // float and double are read in place, which boxes nothing. Otherwise only a nullable or a reference type, whose
    // default is null, can hold one of them.
    internal static bool IsFinite(T value)
    {
        if (typeof(T) == typeof(float))
            return float.IsFinite(Unsafe.As<T, float>(ref value));
        if (typeof(T) == typeof(double))
            return double.IsFinite(Unsafe.As<T, double>(ref value));

        return default(T) is not null
            || !(value is float single && !float.IsFinite(single) || value is double number && !double.IsFinite(number));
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
