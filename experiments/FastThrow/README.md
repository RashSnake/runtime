# FastThrow experiment for .NET 11

Opt-in, single-file Roslyn transform for frequent synchronous business failures. Independent of the native CoreCLR patch. The generated code still allocates a fresh exception, but eligible failures reach the handling code by returning the object through private helpers. They do not enter CLR exception dispatch.

## Try it

Copy this directory outside the runtime source tree to avoid repository-wide MSBuild imports. Use .NET SDK 11.0.101. Save this example as `../Game.cs`.

```cs
using System;

sealed class Rejected : Exception
{
    public Rejected() : base("Insufficient balance")
    {
        HResult = unchecked((int)0xA004FA57);
    }
}

static class Game
{
    static int Debit(int amount)
    {
        if (amount > 100) throw new Rejected();
        return 100 - amount;
    }

    public static int Buy(int amount)
    {
        try { return Debit(amount); }
        catch (Rejected e) { return e.StackTrace == null ? -1 : -2; }
    }

    public static void Main()
    {
        if (Buy(30) != 70 || Buy(101) != -1) throw new Exception("Unexpected result");
        Console.WriteLine("PASS");
    }
}
```

Run in an isolated copy of this directory with a new output path. The tool overwrites its output. Only compile the generated file in the consuming application.

```sh
dotnet build FastThrow.csproj -c Release --disable-build-servers
dotnet bin/Release/net11.0/FastThrow.dll ../Game.cs ../GameFast.cs Rejected Game.Buy
dotnet run --file ../GameFast.cs -c Release --disable-build-servers -p:NuGetAudit=false
```

## Scope and limitations

- Explicitly select a sealed exception in the same self-contained file, a single top-level non-generic owner, and one or more entry methods. The marker is checked at runtime.
- Only direct, unqualified method calls in supported statements are lowered. Only simple typed catch blocks qualify. Unsupported calls may still throw normally. Filters, rethrows, async flows, cleanup regions and implicit caller-info arguments are outside the intended subset. Review the generated source.
- Normal exceptions still throw and can show generated helper names or line numbers. Fast failures have no CLR exception events or trace. The tool checks for an attached debugger and inspects a private .NET 11 field for first-chance subscriptions. Missing metadata or a detected listener causes fallback. Concurrent subscription changes can race the check. Do not use when diagnostic equivalence is required.
- Set `FASTTHROW_DISABLE=1` before starting the process to force actual throws in generated helpers. Compile the original file to disable all rewriting. In a patched runtime the HResult alone still suppresses stack storage.
- Tested on Linux x64 with .NET 11.0.1. This is an experiment, with no guarantee of speedup in an application. The success path pays an extra check. No support claimed for AOT, trimming, Windows or other architectures.
