using BitMagic.Common;
using BitMagic.Compiler.Files;
using BitMagic.TemplateEngine.Objects;
using BitMagic.TemplateEngine.X16;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Newtonsoft.Json;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace BitMagic.TemplateEngine.Compiler;

public static partial class MacroAssembler
{
    // Builds can run at the same time, apart from these.

    // Running a template, as its output, libraries, console and current folder are shared. It's short, most of a build is compiling.
    private static readonly SemaphoreSlim _runLock = new(1, 1);
    // each file in the bin folder
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> _binaryLocks = new(StringComparer.OrdinalIgnoreCase);
    // NuGet packages are extracted to the bin folder
    private static readonly SemaphoreSlim _nugetLock = new(1, 1);

    private static async Task<IDisposable> Lock(SemaphoreSlim semaphore)
    {
        await semaphore.WaitAsync();
        return new LockReleaser(semaphore);
    }

    private sealed class LockReleaser(SemaphoreSlim semaphore) : IDisposable
    {
        public void Dispose() => semaphore.Release();
    }

    public static async Task<ProcessResult> ProcessFile(this ITemplateEngine engine, SourceFileBase source, string filename, TemplateOptions options, IEmulatorLogger logger)
    {
        if (string.IsNullOrWhiteSpace(options.BinFolder))
            options.BinFolder = "bin";

        string currentFolder;

        // a template can change the current folder while it runs, so read it when none are
        using (await Lock(_runLock))
        {
            currentFolder = Directory.GetCurrentDirectory();
            filename = filename.FixFilename();
        }

        var binFolder = Path.GetFullPath(options.BinFolder, currentFolder);

        if (!Directory.Exists(binFolder))
        {
            Directory.CreateDirectory(binFolder);
            logger.LogLine($"  Creating output folder '{binFolder}'");
        }

        var header = GetFileHeader(source.Content);
        if (header != null)
            throw SourceError(filename, header.LineIndex, $"A 'file {header.Kind}' file can't be built on its own. Import it from the main file.");

        var buildState = new GlobalBuildState(binFolder, currentFolder, options);

        // so a library that imports the main file is caught as circular
        if (source.ActualFile)
            buildState.Importing.Add(buildState.FullPath(filename).FixFilename());

        var toReturn = await ProcessFile(engine, source, filename, options, logger, buildState);

        buildState.SourceFiles.Add(toReturn.Result);
        buildState.SourceFiles.Add(source);

        return toReturn.Result;
    }

    private static async Task<(ProcessResult Result, bool RequireBuild)> ProcessFile(this ITemplateEngine engine, ISourceFile source, string filename, TemplateOptions options,
        IEmulatorLogger logger, GlobalBuildState buildState, string indent = "  ", bool isLibrary = false)
    {
        // create or load the assembly to run
        var (assemblyData, @namespace, classname, requireBuild) = await GetAssembly(engine, source, filename, options, logger, buildState, indent, isLibrary);

        return (await CompileFileInProcess(assemblyData, buildState, filename, @namespace, classname, isLibrary, logger, indent), requireBuild);
    }

    private static async Task<(byte[] AssembleyData, string Namespace, string Classname, bool RequireBuild)> GetAssembly(this ITemplateEngine engine, ISourceFile source,
        string filename, TemplateOptions options, IEmulatorLogger logger, GlobalBuildState buildState, string indent, bool isLibrary)
    {
        var lines = source.Content;

        var (@namespace, classname, assemblyName) = GetAssemblyName(source, lines);

        // before anything is built or loaded, as a clashing name would load the other file's cached binary
        var sourcePath = buildState.FullPath(filename).FixFilename();
        var clash = buildState.Names.Register(sourcePath, $"{@namespace}.{classname}");
        if (clash != null)
        {
            // at the 'library' line if there is one, as that's what sets the name
            var libraryLine = lines.ToList().FindIndex(i => _libraryRegex.IsMatch(i));
            throw SourceError(filename, libraryLine, clash);
        }

        var importsBuilt = await BuildImports(engine, source, filename, lines, options, logger, buildState, indent);

        var binaryFilename = Path.Combine(buildState.BinaryFolder, assemblyName);

        // One build at a time checks, builds and saves a file, so another that needs it waits and then loads it. It's
        // taken after the imports are built, so a build only ever holds one. Code that isn't from a file, eg a unit
        // test's, is never loaded from the bin folder, so only needs it to save.
        var binaryLock = _binaryLocks.GetOrAdd(binaryFilename, _ => new SemaphoreSlim(1, 1));
        var lockBuild = source.ActualFile || options.SaveGeneratedTemplate || options.SavePreGeneratedTemplate;

        using var building = lockBuild ? await Lock(binaryLock) : null;

        var requireBuild = RequiresBuild(importsBuilt, source, filename, lines, binaryFilename, logger, buildState, indent);

        byte[] assemblyData;
        if (requireBuild)
        {
            logger.LogLine($"{indent}Building assembly '{Path.GetFileNameWithoutExtension(binaryFilename)}'");

            var templateDefinition = await CreateTemplate(engine, lines, filename, buildState, logger, @namespace, classname, isLibrary);

            assemblyData = CreateAssembly(templateDefinition, lines, assemblyName, engine, logger, buildState, indent);

            if (Directory.Exists(buildState.BinaryFolder))
            {
                using var saving = lockBuild ? null : await Lock(binaryLock);

                FileCache.SetFileData(binaryFilename, assemblyData);

                buildState.BinaryFilenames.Add(binaryFilename);

                await File.WriteAllTextAsync(binaryFilename + ".deps", JsonConvert.SerializeObject(new DependantsFile(templateDefinition, sourcePath)));
            }
            else
            {
                throw new TemplateBuildException($"Output bin folder '{buildState.BinaryFolder}' does not exist.");
            }
        }
        else
        {
            logger.LogLine($"{indent}Loading assembly '{Path.GetFileNameWithoutExtension(binaryFilename)}'");

            if (File.Exists(binaryFilename + ".deps"))
            {
                var dependants = JsonConvert.DeserializeObject<DependantsFile>(File.ReadAllText(binaryFilename + ".deps"));

                if (dependants != null)
                {
                    foreach (var i in dependants.AssemblyFilenames)
                    {
                        buildState.BinaryFilenames.Add(FindFile(i, buildState));
                    }

                    foreach (var i in dependants.References)
                    {
                        buildState.BinaryFilenames.Add(FindFile(i, buildState));
                    }
                }
            }

            assemblyData = FileCache.GetFileData(binaryFilename);
            buildState.BinaryFilenames.Add(binaryFilename);
        }

        return (assemblyData, @namespace, classname, requireBuild);
    }

    private static (string Namespace, string Classname, string AssemblyName) GetAssemblyName(ISourceFile source, IReadOnlyList<string> lines)
    {
        var @namespace = "BitMagic.App." + Path.GetFileNameWithoutExtension(source.Name);
        var className = "Template";

        // 'library Namespace.Class', with the ';' and a comment after it optional
        var match = lines.Select(i => _libraryRegex.Match(i)).FirstOrDefault(i => i.Success);

        if (match != null)
        {
            var name = match.Groups["name"].Value;
            var idx = name.LastIndexOf('.');

            if (idx != -1)
            {
                @namespace = name[..idx];
                className = name[(idx + 1)..];
            }
            else
            {
                className = name;
            }
        }

        // named by the class, not just the namespace, so libraries that share a namespace don't overwrite each other
        return (@namespace, className, $"{@namespace}.{className}.dll");
    }

    /// <summary>
    /// Builds or loads the files this one imports. Returns true if this one has to be built, as one of them was.
    /// </summary>
    private static async Task<bool> BuildImports(ITemplateEngine engine, ISourceFile source, string filename, IReadOnlyList<string> lines, TemplateOptions options, IEmulatorLogger logger, GlobalBuildState buildState, string indent)
    {
        bool newBuild = options.Rebuild;
        // check if there are any imports which could need building, including the view a 'file <kind>' file uses
        foreach (var (importFilename, lineIndex) in GetImportFilenames(lines))
        {
            // search for the file
            string sourceFilename = "";
            var searched = new List<string>();

            // check if its an absolute path               
            if (File.Exists(buildState.FullPath(importFilename)))
            {
                sourceFilename = buildState.FullPath(importFilename);
            }
            else
            {
                searched.Add(buildState.FullPath(importFilename));
            }

            // check if its relative to the source file, if the source file is real
            if (string.IsNullOrWhiteSpace(sourceFilename) && !string.IsNullOrWhiteSpace(source.Path))
            {
                var thisPath = buildState.FullPath(Path.Combine(Path.GetDirectoryName(source.Path), importFilename));
                searched.Add(thisPath);
                if (File.Exists(thisPath))
                    sourceFilename = thisPath;
            }

            if (string.IsNullOrWhiteSpace(sourceFilename) && string.IsNullOrWhiteSpace(Path.GetDirectoryName(importFilename)))
            {
                var thisPath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? "", "Library", importFilename));
                searched.Add(thisPath);
                if (File.Exists(thisPath))
                {
                    sourceFilename = thisPath;

                    // the shipped Initialisation.bmasm is a hand-written registry that sections replace
                    if (string.Equals(Path.GetFileName(thisPath), "Initialisation.bmasm", StringComparison.OrdinalIgnoreCase) && buildState.Warned.Add("initialisation"))
                        logger.LogLine($"{indent}WARNING: '{Path.GetFileName(source.Path)}' imports 'Initialisation.bmasm', which library sections replace. See https://bitmagic.org/templateengine/libraries");
                }
            }

            if (string.IsNullOrWhiteSpace(sourceFilename))
                throw new ImportNotFoundException(importFilename, searched, source.Path);

            // one absolute form, so a file reached by different relative paths is the same file. FixFilename also fixes
            // the case on Windows; on Linux the case is significant, so it's left alone.
            sourceFilename = Path.GetFullPath(sourceFilename).FixFilename();

            buildState.ImportToFilename[(filename, importFilename)] = sourceFilename;

            if (!buildState.FilenameToClassname.ContainsKey(sourceFilename))
            {
                // a file is only in FilenameToClassname once its imports are built, so one still being built is circular
                if (buildState.Importing.Contains(sourceFilename))
                    throw SourceError(filename, lineIndex, $"Circular import: {ImportChain(buildState, sourceFilename)}. Files can't import each other, move what they share to a library they both import.");

                // a backstop for a cycle the paths don't show, eg through a link
                if (buildState.Importing.Count >= MaxImportDepth)
                    throw SourceError(filename, lineIndex, $"Imports are nested more than {MaxImportDepth} deep, so are probably circular: {ImportChain(buildState, sourceFilename)}.");

                var sourceFile = new BitMagicProjectFile(sourceFilename);
                await sourceFile.Load();

                (ProcessResult Result, bool RequireBuild) result;
                buildState.Importing.Add(sourceFilename);
                try
                {
                    result = await ProcessFile(engine, sourceFile, sourceFile.Path, options, logger, buildState, "  " + indent, true);
                }
                finally
                {
                    buildState.Importing.RemoveAt(buildState.Importing.Count - 1);
                }

                var generatedFilename = (Path.GetFileNameWithoutExtension(sourceFile.Path) + ".generated.bmasm"); //.FixFilename();

                result.Result.SetName(generatedFilename);
                result.Result.SetParentAndMap(sourceFile);
                buildState.FilenameToClassname.Add(sourceFilename, $"{result.Result.Namespace}.{result.Result.Classname}");
                buildState.References.Add(result.Result);

                buildState.SourceFiles.Add(sourceFile);
                buildState.SourceFiles.Add(result.Result);

                newBuild |= result.RequireBuild;
            }
        }

        return newBuild;
    }

    private static bool RequiresBuild(bool newBuild, ISourceFile source, string filename, IReadOnlyList<string> lines, string binaryFilename, IEmulatorLogger logger,
        GlobalBuildState buildState, string indent)
    {
        var maxImportTouchDate = DateTime.MinValue;

        foreach (var line in lines.Where(i => i.Trim().StartsWith("include")))
        {
            var regexResult = _includeRegex.Matches(line);

            if (regexResult.Count != 1)
                continue;

            var match = regexResult[0];

            if (!match.Success)
                continue;

            if (!match.Groups.TryGetValue("filename", out Group includeFilename))
                continue;

            if (string.IsNullOrWhiteSpace(includeFilename.Value))
                continue;


            string sourceFilename = "";
            var searched = new List<string>();

            // check if its an absolute path               
            if (File.Exists(buildState.FullPath(includeFilename.Value)))
            {
                sourceFilename = buildState.FullPath(includeFilename.Value);
            }
            else
            {
                searched.Add(buildState.FullPath(includeFilename.Value));
            }

            // check if its relative to the source file, if the source file is real
            if (string.IsNullOrWhiteSpace(sourceFilename) && !string.IsNullOrWhiteSpace(source.Path))
            {
                var thisPath = buildState.FullPath(Path.Combine(Path.GetDirectoryName(source.Path), includeFilename.Value));
                searched.Add(thisPath);
                if (File.Exists(thisPath))
                    sourceFilename = thisPath;
            }

            if (string.IsNullOrWhiteSpace(sourceFilename) && string.IsNullOrWhiteSpace(Path.GetDirectoryName(includeFilename.Value)))
            {
                var thisPath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? "", "Library", includeFilename.Value));
                searched.Add(thisPath);
                if (File.Exists(thisPath))
                    sourceFilename = thisPath;
            }

            if (string.IsNullOrWhiteSpace(sourceFilename))
                throw new ImportNotFoundException(includeFilename.Value, searched, source.Path);

            sourceFilename = sourceFilename.FixFilename();

            var lastChange = FileCache.GetLastWriteTimeUtc(sourceFilename);

            if (lastChange > maxImportTouchDate)
                maxImportTouchDate = lastChange;
        }

        if (newBuild)
            return true;

        if (!source.ActualFile)
            return true;

        if (!File.Exists(binaryFilename))
            return true;

        // an import another build has rebuilt since this was
        foreach (var (importFilename, _) in GetImportFilenames(lines))
        {
            var importClass = buildState.FilenameToClassname[buildState.ImportToFilename[(filename, importFilename)]];
            var importBuilt = FileCache.GetLastWriteTimeUtc(Path.Combine(buildState.BinaryFolder, importClass + ".dll"));

            if (importBuilt > maxImportTouchDate)
                maxImportTouchDate = importBuilt;
        }

        var dependants = ReadDependants(binaryFilename);

        if (dependants?.BuiltBy != BuildIdentity)
        {
            logger.LogLine($"{indent}'{Path.GetFileNameWithoutExtension(binaryFilename)}' was built by a different version of BitMagic.");
            return true;
        }

        // eg the file has moved, or the bin folder is shared with another project that has a file with this name
        if (!BuildNames.SamePath(dependants.Source, buildState.FullPath(filename).FixFilename()))
        {
            logger.LogLine($"{indent}'{Path.GetFileNameWithoutExtension(binaryFilename)}' was built from a different file.");
            return true;
        }

        var binaryWriteTime = FileCache.GetLastWriteTimeUtc(binaryFilename);
        var sourceWritetime = FileCache.GetLastWriteTimeUtc(buildState.FullPath(source.Path));

        return binaryWriteTime < sourceWritetime || binaryWriteTime < maxImportTouchDate;
    }

    private const int MaxImportDepth = 64;

    // eg 'main.bmasm -> a.bmasm -> b.bmasm -> a.bmasm'
    private static string ImportChain(GlobalBuildState buildState, string next) =>
        string.Join(" -> ", buildState.Importing.Append(next).Select(Path.GetFileName));

    /// <summary>
    /// Identifies the template engine that builds a binary: the code generator, the base classes the generated code
    /// derives from, and the install folder (library files are compiled in by their full path). A cached binary built by
    /// anything else, eg an older BitMagic or another X16D sharing the bin folder, can't be loaded and must be rebuilt.
    /// </summary>
    internal static readonly string BuildIdentity = string.Join("|",
        typeof(MacroAssembler).Assembly.ManifestModule.ModuleVersionId,
        typeof(TemplateRunner).Assembly.ManifestModule.ModuleVersionId,
        Path.GetDirectoryName(typeof(MacroAssembler).Assembly.Location) ?? "");

    // null if there isn't one, or it can't be read
    private static DependantsFile? ReadDependants(string binaryFilename)
    {
        var depsFilename = binaryFilename + ".deps";

        if (!File.Exists(depsFilename))
            return null;

        try
        {
            return JsonConvert.DeserializeObject<DependantsFile>(File.ReadAllText(depsFilename));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Regex _importRegex =new Regex(@"^\s*import (?<importName>[\w]+)\s*=\s*\""(?<filename>[\/\\\w\-.: ]+)\""\s*(;.*)?$", RegexOptions.Compiled);  // the ; is optional, and starts a comment
    private static Regex _libraryRegex = new Regex(@"^\s*library\s+\""?(?<name>[\w.]+)\""?\s*(;.*)?$");  // the ; is optional, and starts a comment
    private static Regex _includeRegex = new Regex(@"^\s*include \s*\""(?<filename>[\/\\\w\-.: ]+)\""\s*(;.*)?$");  // the ; is optional, and starts a comment

    /// <summary>
    /// Takes a source file and creates c# file that can be compiled
    /// </summary>
    /// <param name="contents">Input file contents</param>
    /// <returns>File that can be compiled</returns>
    /// <exception cref="ArgumentNullException"></exception>
    private static async Task<PreProcessResult> CreateTemplate(ITemplateEngine engine, IReadOnlyList<string> lines, string filename,
        GlobalBuildState buildState,
        IEmulatorLogger logger, string @namespace = "BitMagic.App", string className = "Template", bool isLibrary = false)
    {
        if (lines == null)
            throw new ArgumentNullException(nameof(lines));

        var output = new List<string>();
        var userHeader = new List<string>();
        var initCode = new List<string>();
        var initMethod = new List<string>();
        var libraries = new List<string>();
        List<string> references = new();
        List<string> assemblyFilenames = new();
        List<TemplateMap> map = new();
        List<string> includedCode = new();

        output.Add("using System;");
        output.Add("using System.Linq;");
        output.Add("using System.Collections;");
        output.Add("using System.Collections.Generic;");
        output.Add("using System.Threading.Tasks;");
        output.Add("using BitMagic.TemplateEngine.Objects;");

        foreach (var ns in engine.Namespaces)
        {
            output.Add($"using {ns};");
        }

        output.Add($"namespace {@namespace}");
        output.Add("{");

        if (isLibrary)
        {
            output.Add($"public class {className} : BitMagic.TemplateEngine.Objects.LibraryBase");
            output.Add("{");
        }
        else
        {
            output.Add($"public class {className} : BitMagic.TemplateEngine.Objects.TemplateRunner");
            output.Add("{");
            output.Add("\tprotected override async Task Execute()");
            output.Add("\t{");
        }

        var startLine = output.Count - 1; // zero based
        var processingHeader = true;

        // a 'file <kind>' file: its body becomes a method its view processes
        var header = isLibrary ? GetFileHeader(lines) : null;
        var view = header == null ? null : GetViewInfo(header, filename, buildState);
        var aliases = GetImportAliases(lines, filename, buildState);
        var importClasses = new List<string>();

        // The body is split where the view's members keyword starts C# for the class, and the next
        // keyword line, eg 'section code', starts another part of it. The parts run in order.
        var bodies = new List<string>();
        var bodyOpen = false;

        for (var lineIndex = 0; lineIndex < lines.Count; lineIndex++)
        {
            var originalLine = lines[lineIndex];
            var line = originalLine.Trim();

            // every line maps to one output line, so line numbers in errors and the source map don't move
            if (header != null && lineIndex == header.LineIndex)
            {
                output.Add("\tprivate static void __body() {");
                bodies.Add("__body");
                bodyOpen = true;
                continue;
            }
            // emtpy line
            if (string.IsNullOrWhiteSpace(line))
            {
                output.Add("");
                continue;
            }

            if (line.StartsWith(';'))
            {
                output.Add("//" + originalLine);
                continue;
            }

            if (line.StartsWith('!'))
            {
                // '!segment' only defines the segment, so the current segment doesn't change
                var directive = Regex.IsMatch(line, @"^!segment(\s|;|$)", RegexOptions.IgnoreCase) ? ".segmentdefine" + line[8..] : $".{line[1..]}";
                initCode.Add(directive);
                output.Add("");
                continue;
            }

            var placeLine = PlaceLine(originalLine, lineIndex, filename, aliases);
            if (placeLine != null)
            {
                output.Add(placeLine);
                continue;
            }

            if (view != null && lineIndex > header!.LineIndex)
            {
                // C# members: what follows goes in the class, so the body part before it ends here
                if (IsMembersLine(originalLine, view))
                {
                    output.Add(bodyOpen ? "\t}" : "");
                    bodyOpen = false;
                    continue;
                }

                var keywordLine = ViewKeywordLine(originalLine, lineIndex, filename, view);
                if (keywordLine != null)
                {
                    // after members, a keyword starts the next part of the body
                    if (!bodyOpen)
                    {
                        var body = $"__body_{bodies.Count + 1}";
                        bodies.Add(body);
                        bodyOpen = true;
                        output.Add($"\tprivate static void {body}() {{ {keywordLine}");
                    }
                    else
                    {
                        output.Add(keywordLine);
                    }

                    continue;
                }
            }

            if (_libraryRegex.IsMatch(line))
            {
                output.Add("");
                continue;
            }

            if (line.StartsWith("import"))
            {
                var regexResult = _importRegex.Matches(line);

                if (regexResult.Count != 1)
                    throw new ImportParseException($"Incorrect syntax in '{line}' (1)");

                var match = regexResult[0];

                if (!match.Success)
                    throw new ImportParseException($"Incorrect syntax in '{line}' (2)");

                if (!match.Groups.TryGetValue("importName", out Group importName))
                    throw new ImportParseException($"Incorrect syntax in '{line}' (3)");

                if (!match.Groups.TryGetValue("filename", out Group importFilename))
                    throw new ImportParseException($"Incorrect syntax in '{line}' (4)");

                if (string.IsNullOrWhiteSpace(importName.Value))
                    throw new ImportParseException($"Incorrect syntax in '{line}' blank importname");

                if (string.IsNullOrWhiteSpace(importFilename.Value))
                    throw new ImportParseException($"Incorrect syntax in '{line}' blank filename");

                if (!buildState.ImportToFilename.TryGetValue((filename, importFilename.Value), out var actualFile))
                    throw new ImportParseException($"File '{importFilename.Value}' does not appear to have been built.");

                var importClassName = buildState.FilenameToClassname[actualFile];
                userHeader.Add($"using {importName.Value} = {importClassName};");
                initMethod.Add($"{ObjectsNamespace}.LibraryBase.InitialiseLibrary({importName.Value});");
                libraries.Add($"private readonly {importClassName} {importName.Value} = {ObjectsNamespace}.LibraryBase.Instance<global::{importClassName}>();");
                importClasses.Add(importClassName);

                output.Add("");
                continue;
            }

            if (line.StartsWith("include"))
            {
                var regexResult = _includeRegex.Matches(line);

                if (regexResult.Count != 1)
                    throw new IncludeParseException($"Incorrect syntax in '{line}' (1)");

                var match = regexResult[0];

                if (!match.Success)
                    throw new IncludeParseException($"Incorrect syntax in '{line}' (2)");

                if (!match.Groups.TryGetValue("filename", out Group includeName))
                    throw new IncludeParseException($"Incorrect syntax in '{line}' (3)");

                if (string.IsNullOrWhiteSpace(includeName.Value))
                    throw new IncludeParseException($"Incorrect syntax in '{line}' blank includename");

                var baseDir = Path.GetDirectoryName(filename);
                var fullPath = buildState.FullPath(Path.Combine(baseDir, includeName.Value));

                if (!File.Exists(fullPath))
                    throw new IncludeParseException($"Cannot find file '{fullPath}'");

                includedCode.Add(fullPath);
                output.Add("");
                continue;
            }

            if (line.StartsWith("using") && processingHeader)
            {
                userHeader.Add(line);

                output.Add("");
                continue;
            }

            if (line.StartsWith("reference"))
            {
                var idx = line.IndexOf(' ');
                var name = line.Substring(idx + 1);

                if (name.EndsWith(';'))
                    name = name.Substring(0, name.Length - 1);

                references.Add(name);

                output.Add("");
                continue;
            }

            if (line.StartsWith("assembly"))
            {
                var name = line.Substring("assembly ".Length);

                var idx = name.IndexOf(';');

                if (idx >= 0)
                    name = name.Substring(0, idx);

                name = name.Trim();

                if (name == "\"\"" || string.IsNullOrWhiteSpace(name))
                {
                    output.Add(""); // keep the line, so later line numbers don't move
                    continue;
                }

                if (name.StartsWith('"') && name.EndsWith('"'))
                    name = name.Substring(1, name.Length - 2);

                assemblyFilenames.Add(name);

                output.Add("");
                continue;
            }

            if (line.StartsWith("nuget"))
            {
                var toParse = line.Substring("nuget ".Length);
                var idx = toParse.IndexOf(';');
                if (idx >= 0)
                    toParse = toParse[..idx];

                toParse = toParse.Trim();

                idx = toParse.IndexOf(',');

                var version = "";
                var name = "";

                if (idx >= 0)
                {
                    name = toParse[..idx].Trim();
                    version = toParse[(idx + 1)..].Trim();
                }
                else
                    name = toParse;

                if (name.StartsWith('"') && name.EndsWith('"'))
                    name = name[1..^1];

                if (version.StartsWith('"') && version.EndsWith('"'))
                    version = version[1..^1];

                using var downloading = await Lock(_nugetLock);
                var files = await NugetManager.DownloadNugetPackage(buildState.BinaryFolder, name, version, logger);

                foreach (var i in files)
                {
                    if (i.EndsWith(".dll"))
                        assemblyFilenames.Add(i);
                }

                output.Add("");
                continue;
            }

            processingHeader = false;

            output.Add(originalLine);
        }

        if (isLibrary)
        {
            if (header != null)
            {
                if (bodyOpen)
                    output.Add("\t}"); // closes the last part of the body

                // the body is its parts, in order
                var body = bodies.Count == 1 ? bodies[0] : $"() => {{ {string.Join(" ", bodies.Select(i => i + "();"))} }}";

                output.Add("\tpublic override void Initialise()");
                output.Add("\t{");
                output.Add($"\t\tglobal::{view!.ClassName}.Process(new {ObjectsNamespace}.ViewFile(Owner, {Verbatim(header.Arguments)}, {body}));");
                output.Add("\t}");

                importClasses.Add(view.ClassName);
            }

            // a library initialises what it imports, first, so a library only another library imports
            // still runs. Each library is only initialised once a build.
            var initialise = importClasses.Distinct().ToList();
            if (initialise.Count != 0)
            {
                output.Add("\tpublic override void InitialiseImports()");
                output.Add("\t{");
                foreach (var importClass in initialise)
                    output.Add($"\t\t{ObjectsNamespace}.LibraryBase.InitialiseLibrary({ObjectsNamespace}.LibraryBase.Instance<global::{importClass}>());");
                output.Add("\t}");
            }

            output.Add("\t}"); // closes class
        }
        else
        {
            output.Add("\t}");

            output.AddRange(libraries);

            output.Add("\tprotected override void Initialise()");
            output.Add("\t{");
            output.AddRange(initCode);
            output.AddRange(initMethod);
            output.Add("\t}");

            output.Add("}"); // closes class
        }

        output.Add("}"); // closes namespace

        startLine += userHeader.Count;

        var allLines = userHeader.Concat(output);

#if DEBUG
        var allText = string.Join("\n", allLines);
#endif
        if (buildState.Options.SavePreGeneratedTemplate)
        {
            File.WriteAllLines(Path.Combine(buildState.BinaryFolder, Path.GetFileName(filename) + ".pretemplate.cs"), allLines);
        }

        var processResult = engine.Process(allLines, startLine, filename, isLibrary);

        if (buildState.Options.SaveGeneratedTemplate)
        {
            File.WriteAllText(Path.Combine(buildState.BinaryFolder, Path.GetFileName(filename) + ".template.cs"), processResult.Code);
        }

        // this is suspect, might not work for libraries
        var cnt = 0; //  isLibrary ? 0 : 1; // this dosen't appear to make a difference
        for (var i = 0; i < processResult.Map.Count; i++)
        {
            if (processResult.Map[i] > 0)
                map.Add(new TemplateMap(cnt, processResult.Map[i]));

            cnt++;
        }

        return new PreProcessResult(references, assemblyFilenames, includedCode, processResult.Code, map, filename, @namespace, className);
    }

    internal sealed record class PreProcessResult(
            List<string> References,
            List<string> AssemblyFilenames,
            List<string> Includes,
            string Content,
            IList<TemplateMap> CodeMap,
            string Filename,
            string Namespace,
            string Classname
        );

    internal sealed class GlobalBuildState
    {
        // Eg 'vera.bmasm' -> 'BitMagic.Vera.Template'
        public Dictionary<string, string> FilenameToClassname { get; } = new();
        // (importing file, import as written) -> the file it resolved to. The same import text can be a different
        // file from a different folder, so it's keyed by the importer too.
        public Dictionary<(string Importer, string Import), string> ImportToFilename { get; } = new();
        // full paths of the files being built, the main file then each import down to the current one
        public List<string> Importing { get; } = new();
        public List<ProcessResult> References { get; } = new();
        // view class -> its keywords, for 'file <kind>' files
        public Dictionary<string, ViewInfo> Views { get; } = new();
        // warnings already logged this build, so each is logged once
        public HashSet<string> Warned { get; } = new();
        public IEnumerable<ProcessResult> AllReferences => References.Union(References.SelectMany(i => i.References));
        public List<string> BinaryFilenames { get; } = new();
        public List<SourceFileBase> SourceFiles { get; } = new();
        public string BinaryFolder { get; }
        // the current folder when the build started
        public string CurrentFolder { get; }
        public TemplateOptions Options { get; }
        public BuildNames Names { get; }
        /// <summary>
        /// Use this rather than Path.GetFullPath, as another build's template can be running with a different current folder.
        /// </summary>
        public string FullPath(string path) => Path.GetFullPath(path, CurrentFolder);

        public GlobalBuildState(string binaryFolder, string currentFolder, TemplateOptions options)
        {
            BinaryFolder = binaryFolder;
            CurrentFolder = currentFolder;
            Options = options;
            Names = options.Names ?? new BuildNames(options.BasePath);
        }
    }

    // used to map the generated code to the original file, eg for error reporting.
    internal record struct TemplateMap(int GeneratedLine, int OriginalLine);

    private static byte[] CreateAssembly(PreProcessResult content, IReadOnlyList<string> source, string contentAssemblyName, ITemplateEngine engine, IEmulatorLogger logger, GlobalBuildState buildState, string indent)
    {
        var toProcess = content.Content;

        if (toProcess == null)
            throw new ArgumentNullException(nameof(toProcess));


        var syntaxTrees = new List<SyntaxTree>();
        syntaxTrees.Add(CSharpSyntaxTree.ParseText(toProcess));

        foreach (var i in content.Includes)
        {
            syntaxTrees.Add(CSharpSyntaxTree.ParseText(File.ReadAllText(i)));
        }

        var assemblies = new List<Assembly>();

        assemblies.AddRange(new[] {
                typeof(object).Assembly,
                Assembly.Load(new AssemblyName("Microsoft.CSharp")),
                Assembly.Load(new AssemblyName("System.Runtime")),
                Assembly.Load(new AssemblyName("mscorlib")),
                Assembly.Load(new AssemblyName("System")),
                Assembly.Load(new AssemblyName("System.Core")),
                typeof(System.Collections.IList).Assembly,
                typeof(System.Collections.Generic.IEnumerable<>).Assembly,
                Assembly.Load(new AssemblyName("System.Linq")),
                Assembly.Load(new AssemblyName("System.Memory")),
                Assembly.Load(new AssemblyName("System.Numerics.Vectors")),
                Assembly.Load(new AssemblyName("System.Numerics")),
                Assembly.Load(new AssemblyName("System.Collections")),
                Assembly.Load(new AssemblyName("System.Linq.Expressions")),
                Assembly.Load(new AssemblyName("System.ObjectModel")),
                Assembly.Load(new AssemblyName("netstandard")),
                typeof(Template).Assembly
                //,
        });

        //        var t = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES").ToString();

        assemblies.AddRange(engine.Assemblies);

        foreach (var assemblyFilename in content.AssemblyFilenames)
        {
            var assemblyInclude = Assembly.LoadFrom(FindFile(assemblyFilename, buildState));
            logger.LogLine($"{indent}Adding File Assembly: {assemblyInclude.FullName}");

            buildState.BinaryFilenames.Add(assemblyInclude.Location);
            assemblies.Add(assemblyInclude);

            //var x = assemblyInclude.GetReferencedAssemblies();
            //Assembly.Load(
        }


        foreach (var include in content.References)
        {
            var assemblyInclude = Assembly.Load(new AssemblyName(include));
            logger.LogLine($"{indent}Adding Referenced Assembly: {assemblyInclude.FullName}");

            buildState.BinaryFilenames.Add(assemblyInclude.Location);
            assemblies.Add(assemblyInclude);
        }

        //foreach (var a in assemblyInclude.GetReferencedAssemblies())
        //{
        //    var am = Assembly.Load(a);
        //    assemblies.Add(am);

        //    var x = am.GetReferencedAssemblies();
        //}


        var builtMetadata = buildState.AllReferences.Select(i => MetadataReference.CreateFromImage(i.CompiledData));
        var metaData = assemblies.Select(i => MetadataReference.CreateFromFile(i.Location)).Union(builtMetadata).ToList();

        var forwarded = new List<Assembly>();

        foreach (var i in syntaxTrees)
        {
            var usings = i.GetUsingNamespaces();

            foreach (var x in ReferenceResolver.ResolveFromNamespaces(usings, "net6.0"))
            {
                if (!metaData.Contains(x))
                    metaData.Add((PortableExecutableReference)x);
            }
        }

        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);

        CSharpCompilation compilation = CSharpCompilation.Create(
            contentAssemblyName,
            syntaxTrees,
            metaData, //assemblies.Select(i => MetadataReference.CreateFromFile(i.Location)).Union(builtMetadata),
            options);

        MemoryStream memoryStream = new MemoryStream();

        EmitResult emitResult = compilation.Emit(memoryStream);

        if (!emitResult.Success)
        {
            var toThrow = new TemplateCompilationException
            {
                GeneratedCode = toProcess,
                CSharpErrors = emitResult.Diagnostics.Where(i => i.Severity == DiagnosticSeverity.Error).ToList(),
                Filename = content.Filename
            };

            foreach (var error in toThrow.CSharpErrors)
            {
                var location = error.Location.GetLineSpan();
                var lineNumber = -1;

                for (var i = 0; i < content.CodeMap.Count; i++)
                {
                    if (content.CodeMap[i].GeneratedLine == location.StartLinePosition.Line)
                    {
                        lineNumber = content.CodeMap[i].OriginalLine;
                        break;
                    }
                }

                toThrow.Errors.Add(new CompilationError()
                {
                    ErrorText = error.GetMessage(),
                    LineNumber = lineNumber
                });
            }

            ExplainErrors(toThrow.Errors, source, engine);

            throw toThrow;
        }

        memoryStream.Position = 0;

        return memoryStream.ToArray();
    }

    // Where an error is on a line that was never meant to be C#, eg an opcode the CPU doesn't have, it says so instead. The rest
    // are left out if there's one of those, as C# goes on to misread the lines around it. Any that are real show once it's fixed.
    private static void ExplainErrors(List<CompilationError> errors, IReadOnlyList<string> source, ITemplateEngine engine)
    {
        var explained = errors.Select(i => i.LineNumber).Distinct()
            .Where(i => i > 0 && i <= source.Count)
            .Select(i => new CompilationError { LineNumber = i, ErrorText = engine.WhyNotCSharp(source[i - 1]) ?? "" })
            .Where(i => i.ErrorText != "")
            .OrderBy(i => i.LineNumber)
            .ToList();

        if (explained.Count == 0)
            return;

        errors.Clear();
        errors.AddRange(explained);
    }

    private static string _runnerLocation = null;

    private static string LocateRunner()
    {
        if (_runnerLocation != null)
            return _runnerLocation;

        const string exeName = "BitMagic.TemplateEngine.Runner.exe";
        var path = Environment.GetEnvironmentVariable("BitMagic.TemplateEngine.Runner");

        if (path != null)
        {
            path = Path.Combine(path, exeName);

            if (File.Exists(path))
            {
                _runnerLocation = path;
                return path;
            }
        }

        var d = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
        path = Path.Combine(d, "TemplateEngine", exeName);

        if (File.Exists(path))
        {
            _runnerLocation = path;
            return path;
        }

        throw new Exception("Cannot find 'BitMagic.TemplateEngine.Runner.exe', consider manually installing and adding evironment variable 'BitMagic.TemplateEngine.Runner' to the path.");
    }

    internal static string FindFile(string filename, GlobalBuildState buildState)
    {
        var f = buildState.FullPath(Path.Combine(buildState.Options.BasePath, filename));
        if (File.Exists(f))
            return f;

        f = Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? "", filename);
        if (File.Exists(f))
            return f;

        f = buildState.FullPath(filename);
        if (File.Exists(f))
            return f;

        throw new AssemblyFileNotFoundException(filename);
    }

    private static async Task<ProcessResult> CompileFileInProcess(byte[] assemblyData, GlobalBuildState buildState, string sourceFilename, string @namespace, string className, bool isLibrary,
        IEmulatorLogger logger, string indent)
    {
        var code = "";

        if (isLibrary)
            return new ProcessResult(new SourceResult(code, Array.Empty<ISourceResultMap>()), assemblyData, buildState, @namespace, className);

        using var ms = new MemoryStream(assemblyData);

        ms.Seek(0, SeekOrigin.Begin);

        // 3. Load and execute in isolation
        var context = new CustomAssemblyLoadContext();
        var assembly = context.LoadFromStream(ms);

        foreach (var i in buildState.AllReferences)
        {
            var ims = new MemoryStream(i.CompiledData);
            context.LoadFromStream(ims);
        }

        foreach (var i in buildState.BinaryFilenames)
        {
            if (!context.HasLoadedAssemblyFromFile(i))
            {
                // LoadFromStream copies the image, so close the file straight away rather than leave it locked.
                using var fs = new FileStream(i, FileMode.Open, FileAccess.Read);
                context.LoadFromStream(fs);
            }
        }

        // a bare filename is in the current folder
        var sourcePath = buildState.FullPath(Path.GetDirectoryName(sourceFilename) is { Length: > 0 } directory ? directory : ".");

        // held to the end of the method
        using var running = await Lock(_runLock);

        var currentDirector = Directory.GetCurrentDirectory();

        // the template's Console output goes to the build log, Console.Error as errors. The debugger
        // talks DAP over the raw stdout stream, not Console.Out, so this doesn't touch the protocol.
        var consoleOut = Console.Out;
        var consoleError = Console.Error;
        using var templateOut = new LoggerTextWriter(logger.LogLine, indent, consoleOut);
        using var templateError = new LoggerTextWriter(logger.LogError, indent, consoleError);

        ISourceResult result;
        try
        {
            Console.SetOut(templateOut);
            Console.SetError(templateError);

            if (!string.IsNullOrWhiteSpace(sourcePath))
                Directory.SetCurrentDirectory(sourcePath);

            var type = assembly.GetType($"{@namespace}.{className}") ?? throw new TemplateBuildException($"Could not find the template type '{@namespace}.{className}' for '{sourceFilename}'.");
            if (type.BaseType == null)
                throw new TemplateBuildException($"Template type '{type.Name}' for '{sourceFilename}' doesn't have a base class.");

            var method = type.BaseType.GetMethod("Run") ?? throw new TemplateBuildException($"Template base class for '{sourceFilename}' doesn't have the method 'Run'.");
            var instance = Activator.CreateInstance(type) ?? throw new TemplateBuildException($"Could not create an instance of '{type.Name}' for '{sourceFilename}'.");

            // each library's Owner is its source file
            LibraryBase.SetOwners(buildState.FilenameToClassname.Select(i => new KeyValuePair<string, string>(i.Value, i.Key)));

            Task<ISourceResult> rs;
            try
            {
                rs = method.Invoke(instance, null) as Task<ISourceResult> ?? throw new TemplateBuildException($"Template '{sourceFilename}' did not return a result.");
            }
            catch (TargetInvocationException e) when (e.InnerException is TemplateSourceException sourceException)
            {
                throw SourceError(sourceException, sourceFilename);
            }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                throw new TemplateRuntimeException(sourceFilename, e.InnerException);
            }

            try
            {
                result = CsasmEngine.Beautify(await rs);
            }
            catch (TemplateSourceException e)
            {
                throw SourceError(e, sourceFilename);
            }
            catch (Exception e) when (e is not TemplateException)
            {
                throw new TemplateRuntimeException(sourceFilename, e);
            }
        }
        finally
        {
            Console.SetOut(consoleOut);
            Console.SetError(consoleError);
            templateOut.Flush();
            templateError.Flush();
            context.Unload();
            Directory.SetCurrentDirectory(currentDirector);
        }

        // create a local copy outside of the context.
        var resultLocal = new SourceResult(result.Code, result.Map.Select(i => new SourceResultMap(i.Line, i.SourceFilename)).ToArray());

        return new ProcessResult(resultLocal, assemblyData, buildState, @namespace, className);
    }

    public static IEnumerable<Assembly> GetForwardedAssemblies(this Assembly assembly)
    {
        if (assembly == null)
            throw new ArgumentNullException(nameof(assembly));

        // Get all [TypeForwardedTo] attributes
        var forwardedTypes = assembly
            .GetCustomAttributes<TypeForwardedToAttribute>()
            .Select(attr => attr.Destination)
            .Where(t => t != null);

        // Resolve the assemblies those types actually live in
        var forwardedAssemblies = forwardedTypes
            .Select(t => t.Assembly)
            .Distinct();

        return forwardedAssemblies;
    }

    public static IReadOnlyList<string> GetUsingNamespaces(this SyntaxTree tree)
    {
        var root = tree.GetCompilationUnitRoot();

        return root.Usings
            .Select(u => u.Name.ToString())
            .ToList();
    }


    private static async Task<ProcessResult> CompileFile(byte[] assemblyData, GlobalBuildState buildState, string sourceFilename, string @namespace, string className, bool isLibrary)
    {
        var code = "";

        if (isLibrary)
            return new ProcessResult(new SourceResult(code, Array.Empty<ISourceResultMap>()), assemblyData, buildState, @namespace, className);

        var exePath = LocateRunner();
        var sb = new StringBuilder();

        sb.Append("-l ");

        foreach (var i in buildState.BinaryFilenames)
        {
            sb.Append($"\"{i}\" ");
        }

        // a bare filename is in the current folder
        var sourcePath = Path.GetFullPath(Path.GetDirectoryName(sourceFilename) is { Length: > 0 } directory ? directory : ".");

        sb.Append("-n ");
        sb.Append(@namespace);
        sb.Append(" -c ");
        sb.Append(@className);
        sb.Append(" -b \"");
        sb.Append(Directory.GetCurrentDirectory());
        sb.Append("\"");
        sb.Append(" -s \"");
        sb.Append(sourcePath);
        sb.Append("\"");

        var arguments = sb.ToString();

        using var process = new Process();

        process.StartInfo.FileName = exePath;
        process.StartInfo.Arguments = arguments;
        process.StartInfo.RedirectStandardError = true;
        process.StartInfo.RedirectStandardOutput = true;
        process.StartInfo.UseShellExecute = false;
        process.StartInfo.WindowStyle = ProcessWindowStyle.Normal;
        process.StartInfo.WorkingDirectory = Path.GetDirectoryName(exePath); // Assembly.GetExecutingAssembly().Location);

        process.Start();

        var stdOut = process.StandardOutput;
        var stdErr = process.StandardError;

        var r = stdOut.ReadToEnd();
        var er = stdErr.ReadToEnd();

        if (!string.IsNullOrEmpty(er))
        {
            throw new Exception("Exception in the runner: \n" + er);
        }

        await process.WaitForExitAsync();

        var result = JsonConvert.DeserializeObject<SourceResult>(r, new JsonSerializerSettings() { TypeNameHandling = TypeNameHandling.Auto });

        return new ProcessResult(result, assemblyData, buildState, @namespace, className);
    }
}

public class CustomAssemblyLoadContext : AssemblyLoadContext
{
    public CustomAssemblyLoadContext() : base(isCollectible: true) { }

    protected override Assembly Load(AssemblyName assemblyName) => null;

    public bool HasLoadedAssemblyFromFile(string filePath)
    {
        var fileName = Path.GetFileNameWithoutExtension(filePath);
        var withExtension = Path.GetFileName(filePath); // the ones built here have the .dll in their name

        return Assemblies.Any(a =>
            string.Equals(a.GetName().Name, fileName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a.GetName().Name, withExtension, StringComparison.OrdinalIgnoreCase));
    }
}