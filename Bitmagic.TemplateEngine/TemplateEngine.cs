using BitMagic.TemplateEngine.Objects;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace BitMagic.TemplateEngine
{
    public interface ITemplateEngine
    {
        string TemplateName { get; }
        ProcessResult Process(IEnumerable<string> lines, int startLine, string sourceFileName, bool isLibrary);
        ISourceResult Beautify(ISourceResult input);
        public IEnumerable<string> Namespaces { get; }
        public IEnumerable<Assembly> Assemblies { get; }

        /// <summary>
        /// For a line that was taken to be C# and doesn't compile, what's wrong if it was meant to be something else. Null if
        /// it's just C#.
        /// </summary>
        string? WhyNotCSharp(string line) => null;
    }

    public sealed record class ProcessResult(string Code, IList<int> Map);

    public class TemplateEngine : ITemplateEngine
    {
        private readonly Regex[] _lineParsers;
        private readonly (Regex Search, Regex Substitute)[] _inLineCSharp;
        private readonly Func<ISourceResult, ISourceResult> _beautify;
        private readonly string[] _namespaces;
        private readonly Assembly[] _assemblies;
        private readonly string[] _variablePrefixes;
        private readonly Regex[] _literalBraces;
        private readonly Func<string, string?> _notCSharp;

        public string TemplateName { get; }
        public bool RequiresTidyup { get; }
        public string TidyMarker { get; }
        public IEnumerable<string> Namespaces => _namespaces;
        public IEnumerable<Assembly> Assemblies => _assemblies;

        internal TemplateEngine(string name, IEnumerable<Regex> lineParsers, IEnumerable<(Regex Search, Regex Substitute)> inLineParsers,
            Func<ISourceResult, ISourceResult> beautify, IEnumerable<string> namespaces, IEnumerable<Assembly> assemblies, IEnumerable<string> variablePrefixs, IEnumerable<Regex> literalBraces, bool requiresTidyup = false, string tidyMarker = "", Func<string, string?>? notCSharp = null)
        {
            _notCSharp = notCSharp ?? (_ => null);
            TemplateName = name;
            _namespaces = namespaces.ToArray();
            _lineParsers = lineParsers.ToArray();
            _inLineCSharp = inLineParsers.ToArray();
            _variablePrefixes = variablePrefixs.ToArray();
            _literalBraces = literalBraces.ToArray();

            _assemblies = assemblies.ToArray();
            _beautify = beautify;
            RequiresTidyup = requiresTidyup;
            TidyMarker = tidyMarker;
        }

        public ProcessResult Process(IEnumerable<string> lines, int startLine, string sourceFileName, bool isLibrary)
        {
            int lineNumber = -startLine;// - lineAdust;// + lineAdust; // was +2!

            var sb = new StringBuilder();
            var map = new List<int>();

            foreach (var line in lines)
            {
                bool matched = false;
                foreach(var r in _lineParsers)
                {
                    var result = r.Match(line);

                    if (result.Success)
                    {
                        var match = result.Groups["line"];

                        if (match.Success)
                        {
                            //map.Add(0);
                            //sb.AppendLine($"BitMagic.TemplateEngine.Objects.Template.SetSourceMap(@\"{sourceFileName}\", {lineNumber + lineAdust});");

                            map.Add(lineNumber);
                            sb.AppendLine(ProcessAsmLine(match.Value, lineNumber - 1, sourceFileName));

                            lineNumber++;
                            //sb.AppendLine($"BitMagic.TemplateEngine.Objects.Template.SetSourceMap(@\"{sourceFileName}\", {lineNumber + lineAdust});");
                            //map.Add(0);
                        }
                        // perform change
                        matched = true;
                        break;
                    }
                }

                var raw = line.Trim();
                var prefix = _variablePrefixes.FirstOrDefault(i => raw.StartsWith(i));

                if (prefix != null)
                {
                    map.Add(lineNumber);
                    sb.AppendLine(ProcessVariableLine(raw.Substring(prefix.Length), lineNumber - 1, sourceFileName));

                    lineNumber++;

                    matched = true;
                }

                if (!matched)
                {
                    map.Add(lineNumber);
                    sb.AppendLine(line);
                    if (lineNumber == 1 && !isLibrary)
                    {
                        //sb.AppendLine($"BitMagic.TemplateEngine.Objects.Template.SetSourceMap(@\"{sourceFileName}\", {lineNumber + lineAdust});");
                        //map.Add(0);
                    }
                    lineNumber++;
                }
            }

#if DEBUG
            var allText = sb.ToString();
#endif

            return new ProcessResult(sb.ToString(), map);
        }

        public string ProcessAsmLine(string input, int lineNumber, string sourceFile)
        {
            var output = _literalBraces.Any(i => i.IsMatch(input)) ? EscapeBraces(input) : input;

            foreach(var r in _inLineCSharp)
            {
                output = r.Search.Replace(output, 
                    m => r.Substitute.Replace(m.Value, @"{${csharp}}")
                    );
            }

            //output = output.Replace("\"", "\\\"");

            if (RequiresTidyup)
            {
                output = output.Trim();
                if (!string.IsNullOrEmpty(TidyMarker))
                {
                    var idx = output.IndexOf(TidyMarker);
                    if (idx != -1)
                        output = output[(idx + 1)..];
                }
            }
            else
            {
                if (output == ".")
                    output = "";
            }

            output = output.Replace("\"", "\"\"");

            return $"BitMagic.TemplateEngine.Objects.Template.WriteLiteral($@\"{output}\", {lineNumber}, @\"{sourceFile}\");";
        }

        // Doubles the braces so they come out as they are, other than in the inline C#.
        private string EscapeBraces(string input)
        {
            var csharp = _inLineCSharp.SelectMany(i => i.Search.Matches(input)).ToArray();
            var sb = new StringBuilder();

            for (var i = 0; i < input.Length; i++)
            {
                sb.Append(input[i]);

                if (input[i] is '{' or '}' && !csharp.Any(m => i >= m.Index && i < m.Index + m.Length))
                    sb.Append(input[i]);
            }

            return sb.ToString();
        }

        public string ProcessVariableLine(string input, int lineNumber, string sourceFile)
        {
            return $"BitMagic.TemplateEngine.Objects.Template.WriteLiteral({input}, {lineNumber}, @\"{sourceFile}\");";
        }

        public ISourceResult Beautify(ISourceResult input) => _beautify(input);

        public string? WhyNotCSharp(string line) => _notCSharp(line);
    }
}