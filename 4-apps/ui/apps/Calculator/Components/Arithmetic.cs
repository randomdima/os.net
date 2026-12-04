using System.Globalization;

namespace Calculator.Components;

/// <summary>A pocket calculator's state: the number shown, the one before it and the operator between, evaluated left to right.</summary>
public sealed class Arithmetic
{
    private double? _left;
    private char? _operator;
    private bool _fresh = true;

    /// <summary>The number being typed, or the last result; "Error" after a division by zero.</summary>
    public string Display { get; private set; } = "0";

    /// <summary>The left operand and the operator waiting for the right one, as "6 ×"; empty for none.</summary>
    public string Pending => _operator is { } op ? $"{Format(_left ?? 0)} {Symbol(op)}" : "";

    public void Digit(char digit)
    {
        if (_fresh || Display == "Error")
        {
            Display = digit == '.' ? "0." : digit.ToString();
            _fresh = false;
        }
        else if (digit != '.' || !Display.Contains('.'))
            Display = Display == "0" && digit != '.' ? digit.ToString() : Display + digit;
    }

    /// <param name="op">One of <c>+ - * /</c>.</param>
    public void Operator(char op)
    {
        if (_operator != null && !_fresh)
            Evaluate();
        if (Display == "Error")
            return;
        _left = Value;
        _operator = op;
        _fresh = true;
    }

    public void Result()
    {
        if (_operator == null)
            return;
        Evaluate();
        _operator = null;
        _fresh = true;
    }

    public void Clear()
    {
        (_left, _operator, _fresh, Display) = (null, null, true, "0");
    }

    private double Value => double.Parse(Display, CultureInfo.InvariantCulture);

    private void Evaluate()
    {
        double left = _left ?? 0, right = Value;
        double? result = _operator switch
        {
            '+' => left + right,
            '-' => left - right,
            '*' => left * right,
            '/' when right != 0 => left / right,
            _ => null,
        };
        Display = result is { } value ? Format(value) : "Error";
        _left = result;
        _fresh = true;
    }

    private static string Format(double value) => value.ToString("G12", CultureInfo.InvariantCulture);

    private static string Symbol(char op) => op switch { '*' => "×", '/' => "÷", '-' => "−", _ => "+" };
}
