// Opt-in experiment for synchronous, explicitly selected C# business failures.
// Build with the .NET 11 SDK and its bundled Roslyn assemblies. See README.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

internal static class FastThrow
{
    record Edit(int Start, int End, string Value);
    record Edge(StatementSyntax Site, InvocationExpressionSyntax Call, MethodDeclarationSyntax Target);
    static string source = "", type = "";
    static SemanticModel model = null!;
    static INamedTypeSymbol error = null!;
    static readonly Dictionary<int, MethodDeclarationSyntax> workers = new();
    static readonly HashSet<int> live = new();
    static readonly Queue<MethodDeclarationSyntax> pending = new();

    static string Apply(SyntaxNode node, List<Edit> changes)
    {
        var span = node is CompilationUnitSyntax ? node.FullSpan : node.Span;
        int cursor = span.Start;
        var b = new System.Text.StringBuilder();
        foreach (var x in changes.OrderBy(c => c.Start))
        {
            if (x.Start < cursor || x.End > span.End) throw new InvalidOperationException("Overlapping edits");
            b.Append(source, cursor, x.Start - cursor).Append(x.Value);
            cursor = x.End;
        }
        return b.Append(source, cursor, span.End - cursor).ToString();
    }

    static bool CallerInfo(SyntaxNode node)
    {
        if (node is not (InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax or ElementAccessExpressionSyntax))
            return false;
        var args = model.GetOperation(node) switch
        {
            IInvocationOperation call => call.Arguments,
            IObjectCreationOperation ctor => ctor.Arguments,
            IPropertyReferenceOperation prop => prop.Arguments,
            _ => default
        };
        return !args.IsDefaultOrEmpty && args.Any(a => a.IsImplicit && a.Parameter != null &&
            a.Parameter.GetAttributes().Any(x => x.AttributeClass?.ToDisplayString() is
                "System.Runtime.CompilerServices.CallerMemberNameAttribute" or
                "System.Runtime.CompilerServices.CallerLineNumberAttribute" or
                "System.Runtime.CompilerServices.CallerFilePathAttribute" or
                "System.Runtime.CompilerServices.CallerArgumentExpressionAttribute"));
    }

    static bool Eligible(MethodDeclarationSyntax m)
    {
        var s = model.GetDeclaredSymbol(m)!;
        return m.Body != null && !s.IsGenericMethod && !s.IsVirtual && !s.IsOverride && !s.IsAbstract &&
            !s.IsAsync && !s.IsExtern && !s.ReturnsByRef && !s.ReturnsByRefReadonly && !s.IsExtensionMethod &&
            s.ExplicitInterfaceImplementations.Length == 0 && s.Parameters.All(p => !p.IsOptional &&
                !p.IsParams && p.RefKind == RefKind.None && !p.IsThis) &&
            s.GetAttributes().All(a => a.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.MethodImplAttribute"
                && a.ConstructorArguments.Length == 1 && Convert.ToInt32(a.ConstructorArguments[0].Value) == 8) &&
            !m.DescendantNodes().Any(n => n is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax
                or GotoStatementSyntax or LabeledStatementSyntax or YieldStatementSyntax or AwaitExpressionSyntax
                or UnsafeStatementSyntax or LockStatementSyntax or UsingStatementSyntax or FixedStatementSyntax
                or CommonForEachStatementSyntax { AwaitKeyword.RawKind: > 0 }
                or LocalDeclarationStatementSyntax { UsingKeyword.RawKind: > 0 });
    }
    static bool IsThrow(ThrowStatementSyntax t) => t.Expression is ObjectCreationExpressionSyntax obj &&
        SymbolEqualityComparer.Default.Equals(model.GetTypeInfo(obj).Type, error);

    static IEnumerable<Edge> Edges(BlockSyntax body)
    {
        foreach (var st in body.DescendantNodes().OfType<StatementSyntax>())
        {
            var expr = st switch
            {
                ReturnStatementSyntax ret => ret.Expression,
                ExpressionStatementSyntax es => es.Expression,
                LocalDeclarationStatementSyntax ld when ld.Declaration.Variables.Count == 1 =>
                    ld.Declaration.Variables[0].Initializer?.Value,
                _ => null
            };
            if (expr is not InvocationExpressionSyntax {Expression: IdentifierNameSyntax} call ||
                call.ArgumentList.Arguments.Any(a => a.NameColon != null) ||
                model.GetSymbolInfo(call).Symbol is not IMethodSymbol method ||
                method.DeclaringSyntaxReferences.Length != 1) continue;
            var decl = method.DeclaringSyntaxReferences[0];
            if (decl.SyntaxTree == model.SyntaxTree && workers.TryGetValue(decl.Span.Start, out var target))
                yield return new(st, call, target);
        }
    }

    static int RewriteCalls(BlockSyntax b, List<Edit> changes, Func<string,string> onError)
    {
        int count = 0;
        foreach (var (site, call, target) in Edges(b).Where(e => live.Contains(e.Target.SpanStart)))
        {
            count++;
            if (pendingSeen.Add(target.SpanStart)) pending.Enqueue(target);
            string val = "__ftValue" + site.SpanStart, err = "__ftPending" + site.SpanStart;
            var args = call.ArgumentList;
            string invoke = "__ftW_" + target.Identifier.ValueText + "(" +
                source[args.OpenParenToken.Span.End..args.CloseParenToken.SpanStart] +
                (args.Arguments.Count == 0 ? "" : ", ") + "out var " + err + ")";
            string code = (site is ExpressionStatementSyntax ? "" : "var " + val + " = ") + invoke +
                "; if (" + err + " is not null) { " + onError(err) + " }";
            if (site is not ExpressionStatementSyntax)
                code += " " + Apply(site, new(){new(call.SpanStart, call.Span.End, val)});
            if (site is not LocalDeclarationStatementSyntax) code = "{ " + code + " }";
            changes.Add(new(site.SpanStart, site.Span.End, code));
        }
        return count;
    }
    static readonly HashSet<int> pendingSeen = new();

    static string Clone(MethodDeclarationSyntax m)
    {
        var b = m.Body!;
        string ret = model.GetDeclaredSymbol(m)!.ReturnsVoid ? "return;" : "return default!;";
        string Fail(string obj) => "__ftError = " + obj + "; " + ret;
        var edits = new List<Edit>();
        foreach (var token in m.Modifiers)
            if (token.IsKind(SyntaxKind.PublicKeyword) || token.IsKind(SyntaxKind.InternalKeyword) ||
                token.IsKind(SyntaxKind.ProtectedKeyword) || token.IsKind(SyntaxKind.PrivateKeyword) ||
                token.IsKind(SyntaxKind.NewKeyword))
                edits.Add(new(token.SpanStart, token.Span.End, ""));
        edits.Add(new(m.ReturnType.SpanStart, m.ReturnType.SpanStart, "private "));
        edits.Add(new(m.Identifier.SpanStart, m.Identifier.Span.End, "__ftW_" + m.Identifier.ValueText));
        int p = m.ParameterList.CloseParenToken.SpanStart;
        edits.Add(new(p,p,(m.ParameterList.Parameters.Count == 0 ? "" : ", ") + "out " + type + " __ftError"));
        edits.Add(new(b.OpenBraceToken.Span.End,b.OpenBraceToken.Span.End," __ftError = null!; "));
        foreach (var t in b.DescendantNodes().OfType<ThrowStatementSyntax>().Where(IsThrow))
        {
            string obj = "__ftNew" + t.SpanStart;
            string code = "{ var " + obj + " = " + t.Expression + "; if (!__ftPolicy.Allows(" + obj +
                ")) throw " + obj + "; " + Fail(obj) + " }";
            edits.Add(new(t.SpanStart,t.Span.End,code));
        }
        RewriteCalls(b, edits, Fail);
        return Apply(m, edits);
    }

    static bool Entry(TryStatementSyntax t, List<Edit> edits)
    {
        if (t.Block.DescendantNodes().OfType<CommonForEachStatementSyntax>().Any() || t.Catches.Count != 1 || t.Finally != null || t.DescendantNodes().OfType<TryStatementSyntax>().Any()
            || t.Ancestors().OfType<TryStatementSyntax>().Any()) return false;
        var c = t.Catches[0];
        if (c.Filter != null || c.Declaration == null ||
            !SymbolEqualityComparer.Default.Equals(model.GetTypeInfo(c.Declaration.Type).Type, error) ||
            c.Block.DescendantNodes().OfType<ThrowStatementSyntax>().Any(x => x.Expression == null)) return false;
        string id = t.SpanStart.ToString(), err = "__ftCaught"+id, handle = "__ftHandle"+id, done = "__ftDone"+id;
        var changes = new List<Edit>();
        if (RewriteCalls(t.Block,changes,x => err+" = "+x+"; goto "+handle+";") == 0) return false;
        bool reach = model.AnalyzeControlFlow(t.Block)!.EndPointIsReachable ||
                     model.AnalyzeControlFlow(c.Block)!.EndPointIsReachable;
        string bind = c.Declaration.Identifier.IsKind(SyntaxKind.None) ? "" : type+" "+c.Declaration.Identifier+" = "+err+";";
        // Keep unmarked exceptions inside the original catch. Fast failures jump past it.
        string code = "{ "+type+" "+err+"; try "+Apply(t.Block, changes)+" "+c+
            (reach ? " goto "+done+"; " : " ")+handle+": { "+bind+" "+c.Block+" } "+(reach ? done+": ; " : "")+"}";
        edits.Add(new(t.SpanStart,t.Span.End,code));
        return true;
    }

    const string Policy = """
    private static class __ftPolicy
    {
        // A listener can be added after the first call. Never cache the event delegate.
        private static readonly global::System.Reflection.FieldInfo Observer = Find();
        private static global::System.Reflection.FieldInfo Find()
        {
            try
            {
                if (global::System.Environment.GetEnvironmentVariable("FASTTHROW_DISABLE") == "1" ||
                    global::System.Environment.Version.Major != 11) return null!;
                return typeof(global::System.AppContext).GetField("FirstChanceException",
                    global::System.Reflection.BindingFlags.NonPublic | global::System.Reflection.BindingFlags.Static)!;
            }
            catch (global::System.Exception) { return null!; }
        }
        internal static bool Allows(global::System.Exception ex)
        {
            if (ex.HResult != unchecked((int)0xA004FA57) || global::System.Diagnostics.Debugger.IsAttached || Observer is null)
                return false;
            try { return Observer.GetValue(null) is null; }
            catch (global::System.Exception) { return false; }
        }
    }
    """;

    public static int Main(string[] args)
    {
        try
        {
            if (args.Length < 4 || Path.GetFullPath(args[0]) == Path.GetFullPath(args[1]))
                throw new ArgumentException("Usage: FastThrow input.cs output.cs SealedException Namespace.Class.Entry [Namespace.Class.More ...]");
            source = File.ReadAllText(args[0]);
            var tree = CSharpSyntaxTree.ParseText(source, path:args[0]);
            var root = tree.GetRoot();
            if (root.ContainsDirectives || root.DescendantTokens().Any(t => t.ValueText.StartsWith("__ft", StringComparison.Ordinal)))
                throw new ArgumentException("Directives or reserved __ft identifiers are unsupported.");
            var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Select(p => MetadataReference.CreateFromFile(p));
            var compilation = CSharpCompilation.Create("FastThrowInput",new[]{tree},refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel:OptimizationLevel.Release));
            static void Check(Compilation comp)
            {
                var errors = comp.GetDiagnostics().Where(d=>d.Severity == DiagnosticSeverity.Error).Take(5).ToArray();
                if (errors.Length != 0) throw new InvalidOperationException(string.Join("\n",errors.Select(x=>x.ToString())));
            }
            Check(compilation);
            model = compilation.GetSemanticModel(tree);
            if (root.DescendantNodes().Any(CallerInfo))
                throw new ArgumentException("Implicit caller information is unsupported");
            error = compilation.GetTypeByMetadataName(args[2]) ?? throw new ArgumentException("Unknown exception type");
            var parent = error.BaseType;
            while (parent != null && parent.ToDisplayString() != "System.Exception") parent = parent.BaseType;
            if (!error.IsSealed || error.IsGenericType || parent == null || error.DeclaringSyntaxReferences.Length != 1)
                throw new ArgumentException("Select a sealed exception declared in this file");
            type = error.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            var owners = args.Skip(3).Select(s => s[..s.LastIndexOf('.')]).Distinct().ToArray();
            if (owners.Length != 1 || compilation.GetTypeByMetadataName(owners[0]) is not { IsGenericType:false } owner ||
                owner.DeclaringSyntaxReferences.Single().GetSyntax() is not ClassDeclarationSyntax cls || owner.ContainingType != null)
                throw new ArgumentException("Select methods in one non-generic top-level class");
            var methods = cls.Members.OfType<MethodDeclarationSyntax>().GroupBy(m=>m.Identifier.ValueText)
                .Where(g=>g.Count()==1).Select(g=>g.Single()).Where(Eligible).ToDictionary(m=>m.Identifier.ValueText);
            var entries = args.Skip(3).Select(a=>a[(a.LastIndexOf('.')+1)..]).Distinct().ToArray();
            foreach (var m in methods.Values)
                if (!entries.Contains(m.Identifier.ValueText) && !m.Body!.DescendantNodes().Any(n => n is TryStatementSyntax or CommonForEachStatementSyntax))
                    workers.Add(m.SpanStart,m);
            foreach (var m in workers.Values)
                if (m.Body!.DescendantNodes().OfType<ThrowStatementSyntax>().Any(IsThrow)) live.Add(m.SpanStart);
            int size;
            do
            {
                size = live.Count;
                foreach (var m in workers.Values)
                    if (Edges(m.Body!).Any(e=>live.Contains(e.Target.SpanStart))) live.Add(m.SpanStart);
            } while (size != live.Count);
            var edits = new List<Edit>();
            foreach (string name in entries)
            {
                if (!methods.TryGetValue(name,out var m) ||
                    m.Body!.DescendantNodes().OfType<TryStatementSyntax>().Count(t => Entry(t, edits)) == 0)
                    throw new ArgumentException("No eligible catch and call path for "+name);
            }
            int sites = edits.Count, pos = cls.CloseBraceToken.SpanStart;
            edits.Add(new(pos,pos,"\n"+Policy+"\n"));
            while (pending.TryDequeue(out var m)) edits.Add(new(pos,pos,Clone(m)+"\n"));
            var generated = CSharpSyntaxTree.ParseText(Apply(root,edits), path:args[1]);
            Check(compilation.ReplaceSyntaxTree(tree,generated));
            string output = generated.GetRoot().NormalizeWhitespace(eol:"\n").ToFullString()+"\n";
            var checkTree = CSharpSyntaxTree.ParseText(output,path:args[1]);
            if (!SyntaxFactory.AreEquivalent(generated.GetRoot(), checkTree.GetRoot()))
                output = generated.GetText().ToString();
            else
                Check(compilation.ReplaceSyntaxTree(tree, checkTree));
            File.WriteAllText(args[1],output);
            Console.WriteLine($"FastThrow: {sites} catch site(s), {pendingSeen.Count} worker(s). Check generated source before deployment.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
    }
}
