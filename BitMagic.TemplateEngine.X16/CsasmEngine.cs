using BitMagic.Common;
using BitMagic.Machines;
using BitMagic.TemplateEngine.Objects;
using System.Text;
using System.Text.RegularExpressions;

namespace BitMagic.TemplateEngine.X16;

public static class CsasmEngine
{
    /// <summary>
    /// An engine for a file on its own, without a project to say which CPU it's for. That's from its .cpu or .machine.
    /// </summary>
    public static ITemplateEngine CreateEngine(IEnumerable<string> source) => CreateEngine(Target.Find(source));

    /// <summary>
    /// An engine for the default machine's CPU.
    /// </summary>
    public static ITemplateEngine CreateEngine() => CreateEngine([]);

    /// <summary>
    /// An engine for a CPU. A line that starts with one of its opcodes is code.
    /// </summary>
    public static ITemplateEngine CreateEngine(Target target) => TemplateEngineBuilder
            .As("csasm")
            // the opcode, which can have the size of its parameter on it (lda.w)
            .WithUnderlying(new Regex($@"^\s*(?<line>((?i)({string.Join('|', target.Cpu.OpCodes.Keys.Select(Regex.Escape))})(\.[bwl])?(\s+.*|)))$", RegexOptions.Compiled))
            // bmasm lines, anything that starts with a . or a ;
            .WithUnderlying(new Regex(@"^\s*(?<line>([\.;].*))$", RegexOptions.Compiled))
            // imbedded csharp, eg lda @( csharp_variable ) - https://stackoverflow.com/questions/17003799/what-are-regular-expression-balancing-groups
            .WithCSharpInline(new Regex(@"(?<csharp>(@[^\s](?:[^\(\)]|(?<open>\()|(?<-open>\)))+(?(open)(?!))\)))", RegexOptions.Compiled), new Regex(@"(@\()(?<csharp>(.*))(\))", RegexOptions.Compiled))
            .WithCSharpRawVariablePrefix("@")
            // messages have expressions for the debugger in them, eg .log "A is {CPU.A}"
            .WithLiteralBraces(new Regex(@"^\.(?i:log|exception)\b", RegexOptions.Compiled))
            .WithBeautifier(Beautify)
            .WithNotCSharp(line => OtherCpu.Match(line) is { Success: true } match ? target.OpCodeElsewhere(match.Groups["code"].Value.ToLowerInvariant()) : null)
            //.WithNamespace("BM = BitMagic.TemplateEngine.X16.Helper")
            //.WithAssembly(typeof(Helper).Assembly)
            .Build();

    // What would be code if the CPU had the opcode, but not C# that sets something with the same name (per = 5)
    private static readonly Regex OtherCpu = new(@"^\s*(?<code>[a-zA-Z]\w*)(\.[bwlBWL])?(\s*;.*|\s+(?!([-+*/%|&^]|<<|>>)?=).*|)$", RegexOptions.Compiled);

    private static readonly Regex Label = new(@"^(\.[\w\-_]+\:)", RegexOptions.Compiled);

    // Code and directives are indented by the scope and procs they're in, following how the compiler treats them:
    // procs nest, a scope doesn't (a new .scope replaces the current one), and .scope, .segment and .endsegment
    // all go back to the segment's default procedure. The exception is a .scope opened inside a proc, which is
    // indented within it and returns to it at its .endscope. Labels stay at the left.
    public static ISourceResult Beautify(ISourceResult input)
    {
        var sb = new StringBuilder();
        var lines = input.Code.Split('\n');
        var inScope = false;
        var procDepth = 0;
        var baseIndent = 0; // indent of the proc a nested scope was opened in
        var nested = new Stack<(bool inScope, int procDepth, int baseIndent)>();
        var lastBlank = true; // so nothing is inserted before the first line
        var map = new List<ISourceResultMap>();
        var idx = 0;

        void AddBlank()
        {
            sb.AppendLine();
            map.Add(new SourceResultMap(0, ""));
            lastBlank = true;
        }

        foreach (var l in lines)
        {
            if (l == null)
                continue;

            var line = l.Trim();
            var isBlank = line.Length == 0;

            // collapse runs of blank lines, dropping their map entries with them
            if (isBlank && lastBlank)
            {
                idx++;
                continue;
            }

            var isProc = IsDirective(line, ".proc");
            var isEndProc = IsDirective(line, ".endproc");
            var isScope = IsDirective(line, ".scope");
            var isEndScope = IsDirective(line, ".endscope");
            var isLabel = Label.IsMatch(line);

            var isSegment = IsDirective(line, ".segment") || IsDirective(line, ".endsegment");

            if (isSegment)
            {
                nested.Clear();
                baseIndent = 0;
                inScope = false;
                procDepth = 0;
            }
            else if (isEndScope && nested.Count > 0)
            {
                // back to the proc the scope was opened in
                (inScope, procDepth, baseIndent) = nested.Pop();
            }
            else if (isScope && procDepth > 0)
            {
                // a scope opened inside a proc nests, rather than replacing the current one
                nested.Push((inScope, procDepth, baseIndent));
                baseIndent += (inScope ? 1 : 0) + procDepth;
                inScope = false;
                procDepth = 0;
            }
            else if (isScope || isEndScope)
            {
                // replaces the current scope, inside a nested scope this stays within the proc it was opened in
                inScope = false;
                procDepth = 0;
            }

            if (isEndProc && procDepth > 0)
                procDepth--;

            if ((isProc || isScope || isLabel) && !lastBlank)
                AddBlank();

            var indent = baseIndent + (inScope ? 1 : 0) + procDepth;
            if (!isLabel && !isBlank && indent > 0)
                sb.Append('\t', indent);

            sb.AppendLine(line);
            if (input.Map.Length > idx)
                map.Add(input.Map[idx]);
            idx++;

            lastBlank = isBlank;

            if (isScope)
                inScope = true;

            if (isProc)
                procDepth++;

            if (isEndProc || isEndScope)
                AddBlank();
        }
        map.Add(new SourceResultMap(0, ""));

        return new SourceResult(sb.ToString(), map.ToArray());
    }

    // The line is the directive, rather than one that starts with the same letters. eg .proc, but not .process_data: or .scopedelimiter
    private static bool IsDirective(string line, string directive) =>
        line.StartsWith(directive, StringComparison.InvariantCultureIgnoreCase) &&
        (line.Length == directive.Length || char.IsWhiteSpace(line[directive.Length]) || line[directive.Length] == ';');
}
