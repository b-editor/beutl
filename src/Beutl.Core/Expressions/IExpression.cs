namespace Beutl;

public interface IExpression<out T> : IExpression
{
    T Evaluate(ExpressionContext context);

    // The expression this one replaced, which the property gets back once this one is removed.
    new IExpression<T>? Replaced => null;

    Type IExpression.ResultType => typeof(T);

    IExpression? IExpression.Replaced => Replaced;
}

public interface IExpression
{
    string ExpressionString { get; }

    Type ResultType { get; }

    IExpression? Replaced => null;

    bool Validate(out string? error);
}

// An expression that can be put over another one, which it keeps as its Replaced.
internal interface IReplacingExpression<T> : IExpression<T>
{
    IExpression<T> WithReplaced(IExpression<T>? replaced);
}

// An expression that keeps the object it resolved, as a reference keeps the object its Id names, until it finds on an
// evaluation that the object left the scene.
internal interface IObjectCachingExpression : IExpression
{
    ICoreObject? CachedObject { get; }

    // The next evaluation resolves the object again.
    void ForgetCachedObject();
}
