using System.Globalization;
using NCalc;
using NCalc.Exceptions;

namespace ThreeChartDemo.Services;

/// <summary>
/// Wraps an NCalc expression f(x, y, t) or time-independent initial value f(x, y).
/// Supported: + - * / %, parentheses, comparison, and functions such as Sin, Cos, Tan,
/// Asin, Acos, Atan, Atan2, Sqrt, Abs, Exp, Log, Log10, Pow, Floor, Ceiling, Round, Min,
/// Max, Sign, IF(cond, a, b). Built-in function names are case-insensitive (sin == Sin).
/// Variables: x, y (and t when allowTime is true). Constants: pi, e.
/// NOTE: use Pow(x, 2) for powers ("^" is not power in NCalc).
/// </summary>
public sealed class FunctionEvaluator
{
    private readonly Expression _expression;
    private readonly bool _allowTime;

    public FunctionEvaluator(string formula, bool allowTime = true)
    {
        _allowTime = allowTime;
        _expression = new Expression(formula, ExpressionOptions.IgnoreCaseAtBuiltInFunctions);
        _expression.Parameters["pi"] = Math.PI;
        _expression.Parameters["e"] = Math.E;
        _expression.Parameters["x"] = 0.5;
        _expression.Parameters["y"] = 0.25;

        if (allowTime)
        {
            _expression.Parameters["t"] = 0.0;
        }
        else
        {
            _expression.EvaluateParameter += static (name, _) =>
            {
                if (string.Equals(name, "t", StringComparison.OrdinalIgnoreCase))
                    throw new FormatException("Variable 't' is not allowed here: the initial value f(x, y) must not depend on t.");
            };
        }

        // Validate once: syntax errors / unknown functions / unknown variables throw here.
        try
        {
            _expression.Evaluate();
        }
        catch (FormatException)
        {
            throw;
        }
        catch (NCalcException ex)
        {
            throw new FormatException(ex.Message, ex);
        }
        catch (ArgumentException ex)
        {
            throw new FormatException(ex.Message, ex);
        }
        catch (Exception)
        {
            // e.g. a math error at the probe point - not a syntax problem, ignore.
        }
    }

    /// <summary>Evaluates time-independent f(x, y). Returns NaN where the function is undefined.</summary>
    public double Evaluate(double x, double y)
    {
        _expression.Parameters["x"] = x;
        _expression.Parameters["y"] = y;
        if (_allowTime) _expression.Parameters["t"] = 0.0;
        return EvaluateCore();
    }

    /// <summary>Evaluates f(x, y, t). Returns NaN where the function is undefined.</summary>
    public double Evaluate(double x, double y, double t)
    {
        _expression.Parameters["x"] = x;
        _expression.Parameters["y"] = y;
        if (_allowTime) _expression.Parameters["t"] = t;
        return EvaluateCore();
    }

    private double EvaluateCore()
    {
        try
        {
            var result = _expression.Evaluate();
            return result is null ? double.NaN : Convert.ToDouble(result, CultureInfo.InvariantCulture);
        }
        catch (Exception)
        {
            return double.NaN;
        }
    }
}