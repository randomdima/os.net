namespace NestedLib;

/// <summary>Statics per copy of the library, and a contract of the host's, which every copy must share.</summary>
public static class Probe
{
    public static int Count;

    public static int Next() => ++Count;

    public static System.Type Contract => typeof(OsNet.Apps.IAppManager);
}

public sealed class Token;

/// <summary>Made by reflection with a <see cref="Token"/> of its own copy: the constructor's parameter type must be that copy's.</summary>
public sealed class Holder(Token token)
{
    public Token Token { get; } = token;
}
