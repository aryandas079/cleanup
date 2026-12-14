using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace CrispHaze;

internal enum TokenKind { Plain, Comment, Keyword, String, Constant, Function, Type, Tag, Attribute, Variable, Inserted, Deleted }

internal readonly record struct CodeToken(string Text, TokenKind Kind);

/// <summary>
/// A small, dependency-free highlighter for the Space-bar preview. It works line by line on the output,
/// but scans the whole text once so block comments and multi-line strings keep their color.
/// </summary>
internal static class SyntaxHighlighter
{
    private sealed record Language(
        string Name,
        string Family,
        string[] LineComments,
        (string Open, string Close)? BlockComment = null,
        string Quotes = "\"'",
        string Keywords = "",
        bool Types = true,
        bool IgnoreCase = false);

    private static readonly (string, string) CBlock = ("/*", "*/");

    private const string CSharpWords = "abstract add alias as ascending async await base bool break by byte case catch char checked class const continue decimal default delegate descending do double else enum event explicit extern finally fixed float for foreach from get global goto group if implicit in init int interface internal into is join let lock long managed nameof namespace new not null object on operator or orderby out override params partial private protected public readonly record ref remove required return sbyte sealed select set short sizeof stackalloc static string struct switch this throw try typeof uint ulong unchecked unsafe ushort using var virtual void volatile when where while with yield";
    private const string JsWords = "abstract any as asserts async await boolean break case catch class const constructor continue debugger declare default delete do else enum export extends finally for from function get if implements import in infer instanceof interface is keyof let module namespace never new number object of private protected public readonly return satisfies set static string super switch symbol this throw try type typeof undefined unique unknown var void while with yield";
    private const string JavaWords = "abstract assert boolean break byte case catch char class const continue default do double else enum extends final finally float for goto if implements import instanceof int interface long native new package private protected public record return sealed short static strictfp super switch synchronized this throw throws transient try var void volatile while yield";
    private const string CWords = "alignas alignof and asm auto bool break case catch char class concept const consteval constexpr constinit const_cast continue co_await co_return co_yield decltype default delete do double dynamic_cast else enum explicit export extern float for friend goto if inline int long mutable namespace new noexcept not nullptr operator or private protected public register reinterpret_cast requires return short signed sizeof static static_assert static_cast struct switch template this thread_local throw try typedef typeid typename union unsigned using virtual void volatile wchar_t while #include #define #if #ifdef #ifndef #else #elif #endif #pragma";
    private const string PythonWords = "and as assert async await break case class continue def del elif else except finally for from global if import in is lambda match nonlocal not or pass raise return try while with yield self";
    private const string GoWords = "break case chan const continue default defer else fallthrough for func go goto if import interface map package range return select struct switch type var";
    private const string RustWords = "as async await break const continue crate dyn else enum extern fn for if impl in let loop match mod move mut pub ref return self Self static struct super trait type unsafe use where while";
    private const string RubyWords = "alias and begin break case class def defined do else elsif end ensure for if in module next not or redo rescue retry return self super then undef unless until when while yield require attr_accessor attr_reader puts";
    private const string PhpWords = "abstract and array as break callable case catch class clone const continue declare default do echo else elseif empty enum extends final finally fn for foreach function global goto if implements include instanceof insteadof interface isset list match namespace new or print private protected public readonly require require_once return static switch throw trait try unset use var while xor yield";
    private const string SwiftWords = "actor as associatedtype async await break case catch class continue default defer deinit do else enum extension fallthrough fileprivate for func guard if import in init inout internal is let operator private protocol public repeat return self static struct subscript super switch throw throws try typealias var where while";
    private const string KotlinWords = "abstract actual annotation as break by catch class companion const constructor continue data do else enum expect final finally for fun get if import in infix init inline inner interface internal is lateinit object open operator out override package private protected public return sealed set super suspend this throw try typealias val var vararg when where while";
    private const string SqlWords = "add all alter and any as asc begin between by case check column commit constraint create cross database default delete desc distinct drop else end exec exists foreign from full function group having if in index inner insert into is join key left like limit not null offset on or order outer primary procedure references right rollback select set table then top transaction trigger union unique update values view when where with int varchar nvarchar datetime decimal bit float";
    private const string ShellWords = "alias case cd do done echo elif else esac eval exec exit export fi for function if in local read return set shift source then trap unset until while";
    private const string PowerShellWords = "begin break catch class continue data do dynamicparam else elseif end enum exit filter finally for foreach from function if in param process return switch throw trap try until using while";
    private const string BatchWords = "call cd choice cls copy del dir echo else endlocal errorlevel exist exit for goto if in mkdir move not pause popd pushd rem rmdir set setlocal shift start title";
    private const string Literals = "true false null none True False None nil NULL nullptr undefined NaN $true $false $null";

    private static readonly Language CSharp = new("C#", "c", ["//"], CBlock, Keywords: CSharpWords);
    private static readonly Language JavaScript = new("JavaScript", "c", ["//"], CBlock, "\"'`", JsWords);
    private static readonly Language TypeScript = JavaScript with { Name = "TypeScript" };
    private static readonly Language Python = new("Python", "c", ["#"], Keywords: PythonWords);
    private static readonly Language PowerShell = new("PowerShell", "shell", ["#"], ("<#", "#>"), Keywords: PowerShellWords, Types: false, IgnoreCase: true);
    private static readonly Language Shell = new("Shell", "shell", ["#"], Keywords: ShellWords, Types: false);
    private static readonly Language Xml = new("XML", "markup", []);
    private static readonly Language Json = new("JSON", "json", ["//"], CBlock, "\"", Types: false);
    private static readonly Language Css = new("CSS", "css", [], CBlock);
    private static readonly Language Yaml = new("YAML", "config", ["#"], Types: false);
    private static readonly Language Ini = new("Config", "config", ["#", ";"], Types: false);
    private static readonly Language Diff = new("Diff", "diff", []);
    private static readonly Language PlainText = new("Text", "plain", []);

    private static readonly Dictionary<string, Language> ByExtension = Build();

    private static Dictionary<string, Language> Build()
    {
        var map = new Dictionary<string, Language>(StringComparer.OrdinalIgnoreCase);
        void Add(Language language, string extensions)
        {
            foreach (var extension in extensions.Split(' ')) map[extension] = language;
        }
        Add(CSharp, "cs csx cake");
        Add(JavaScript, "js mjs cjs jsx javascript");
        Add(TypeScript, "ts tsx mts cts typescript");
        Add(new("Java", "c", ["//"], CBlock, Keywords: JavaWords), "java");
        Add(new("C/C++", "c", ["//"], CBlock, Keywords: CWords), "c h cpp cc cxx hpp hh hxx ino cuda glsl hlsl");
        Add(Python, "py pyw pyi python");
        Add(new("Go", "c", ["//"], CBlock, "\"'`", GoWords), "go golang");
        Add(new("Rust", "c", ["//"], CBlock, "\"", RustWords), "rs rust");
        Add(new("Ruby", "c", ["#"], Keywords: RubyWords), "rb rake gemspec ruby");
        Add(new("PHP", "c", ["//", "#"], CBlock, Keywords: PhpWords), "php");
        Add(new("Swift", "c", ["//"], CBlock, "\"", SwiftWords), "swift");
        Add(new("Kotlin", "c", ["//"], CBlock, Keywords: KotlinWords), "kt kts kotlin");
        Add(new("Dart", "c", ["//"], CBlock, Keywords: JavaWords + " async await var late required"), "dart");
        Add(new("Scala", "c", ["//"], CBlock, Keywords: JavaWords + " def val object trait match with"), "scala gradle groovy");
        Add(new("SQL", "c", ["--"], CBlock, "'", SqlWords, Types: false, IgnoreCase: true), "sql");
        Add(new("Lua", "c", ["--"], Keywords: "and break do else elseif end for function goto if in local not or repeat return then until while", Types: false), "lua");
        Add(new("R", "c", ["#"], Keywords: "if else for while repeat function return next break in library", Types: false), "r");
        Add(new("Visual Basic", "c", ["'"], Quotes: "\"", Keywords: "and as byref byval class dim each else elseif end enum exit for friend function get if imports in inherits interface is loop me module namespace new next not of or private property protected public return select set shared static sub then throw to try until using when while with", IgnoreCase: true), "vb vbs bas");
        Add(new("F#", "c", ["//"], ("(*", "*)"), "\"", "abstract and as async begin class do done elif else end exception extern for fun function if in inherit inline interface internal lazy let match member module mutable namespace new not of open or override private public rec return static struct then to try type use val when while with yield"), "fs fsx fsi");
        Add(PowerShell, "ps1 psm1 psd1 powershell pwsh");
        Add(Shell, "sh bash zsh fish shell makefile mk dockerfile cmake");
        Add(new("Batch", "shell", ["rem ", "::", "REM "], Quotes: "\"", Keywords: BatchWords, Types: false, IgnoreCase: true), "bat cmd batch");
        Add(Xml, "xml xaml html htm xhtml svg csproj vbproj fsproj vcxproj props targets config resx manifest appxmanifest nuspec plist vue svelte rss xsd xsl");
        Add(Json, "json jsonc json5 ipynb webmanifest geojson har lock");
        Add(Css, "css scss sass less");
        Add(Yaml, "yml yaml");
        Add(Ini, "ini cfg conf toml env properties editorconfig gitconfig gitattributes gitignore dockerignore npmrc reg inf");
        Add(Diff, "diff patch");
        Add(PlainText, "txt log csv tsv text sln md");
        return map;
    }

    private static Language For(string nameOrTag)
    {
        var name = Path.GetFileName(nameOrTag);
        var extension = Path.GetExtension(name).TrimStart('.');
        // "Dockerfile", "Makefile", ".gitignore" and fence tags such as "cs" have no extension of their own.
        var key = extension.Length > 0 ? extension : name.TrimStart('.');
        return ByExtension.TryGetValue(key, out var language) ? language : PlainText;
    }

    public static string LanguageName(string nameOrTag) => For(nameOrTag).Name;

    /// <summary>Splits <paramref name="text"/> into lines of colored tokens. Line endings must be "\n".</summary>
    public static List<List<CodeToken>> Highlight(string text, string nameOrTag)
    {
        var language = For(nameOrTag);
        var tokens = new List<CodeToken>();
        switch (language.Family)
        {
            case "markup": Markup(text, tokens); break;
            case "css": Stylesheet(text, tokens); break;
            case "diff": DiffLines(text, tokens); break;
            case "plain": tokens.Add(new(text, TokenKind.Plain)); break;
            default: General(text, language, tokens); break;
        }

        var lines = new List<List<CodeToken>> { new() };
        foreach (var token in tokens)
        {
            var parts = token.Text.Split('\n');
            for (int i = 0; i < parts.Length; i++)
            {
                if (i > 0) lines.Add(new());
                if (parts[i].Length > 0) lines[^1].Add(token with { Text = parts[i] });
            }
        }
        return lines;
    }

    private static void General(string s, Language language, List<CodeToken> output)
    {
        var comparer = language.IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var keywords = language.Keywords.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(comparer);
        var literals = Literals.Split(' ').ToHashSet(comparer);
        bool config = language.Family == "config", json = language.Family == "json", shell = language.Family == "shell";
        int i = 0, plain = 0;

        void Emit(int start, int end, TokenKind kind)
        {
            if (start > plain) output.Add(new(s[plain..start], TokenKind.Plain));
            output.Add(new(s[start..end], kind));
            plain = i = end;
        }
        bool At(string value) => string.CompareOrdinal(s, i, value, 0, value.Length) == 0;
        bool LineStart()
        {
            for (int k = i - 1; k >= 0 && s[k] != '\n'; k--)
                if (!char.IsWhiteSpace(s[k]) && s[k] != '-') return false;
            return true;
        }
        int EndOfLine(int from)
        {
            int end = s.IndexOf('\n', from);
            return end < 0 ? s.Length : end;
        }

        while (i < s.Length)
        {
            char c = s[i];
            if (language.BlockComment is { } block && At(block.Open))
            {
                int end = s.IndexOf(block.Close, i + block.Open.Length, StringComparison.Ordinal);
                Emit(i, end < 0 ? s.Length : end + block.Close.Length, TokenKind.Comment);
                continue;
            }
            if (language.LineComments.Any(At) && (!(config || shell) || i == 0 || char.IsWhiteSpace(s[i - 1])))
            {
                Emit(i, EndOfLine(i), TokenKind.Comment);
                continue;
            }
            if (config && c == '[' && LineStart())
            {
                Emit(i, EndOfLine(i), TokenKind.Function);
                continue;
            }
            if (config && LineStart() && (char.IsLetterOrDigit(c) || c is '_' or '"' or '.'))
            {
                int end = EndOfLine(i), split = s.AsSpan(i, end - i).IndexOfAny(':', '=');
                if (split > 0)
                {
                    Emit(i, i + split, TokenKind.Tag);
                    continue;
                }
            }
            if (language.Quotes.Contains(c))
            {
                // Triple quotes (Python, C# raw strings) and verbatim strings may span lines.
                bool triple = i + 2 < s.Length && s[i + 1] == c && s[i + 2] == c;
                bool verbatim = c == '"' && i > 0 && s[i - 1] == '@';
                bool multiline = triple || verbatim || c == '`';
                int k = i + (triple ? 3 : 1);
                for (; k < s.Length; k++)
                {
                    if (!multiline && s[k] == '\n') break;
                    if (s[k] == '\\' && !verbatim && !config) { k++; continue; }
                    if (s[k] != c) continue;
                    if (triple)
                    {
                        if (k + 2 < s.Length && s[k + 1] == c && s[k + 2] == c) { k += 3; break; }
                        continue;
                    }
                    if (verbatim && k + 1 < s.Length && s[k + 1] == '"') { k++; continue; }
                    k++;
                    break;
                }
                k = Math.Min(k, s.Length);
                var kind = TokenKind.String;
                if (json)
                {
                    int next = k;
                    while (next < s.Length && char.IsWhiteSpace(s[next])) next++;
                    if (next < s.Length && s[next] == ':') kind = TokenKind.Tag;
                }
                Emit(i, k, kind);
                continue;
            }
            if (shell && c == '$' && i + 1 < s.Length && (char.IsLetter(s[i + 1]) || s[i + 1] is '_' or '{'))
            {
                int k = i + 1;
                while (k < s.Length && (char.IsLetterOrDigit(s[k]) || s[k] is '_' or ':' or '{' or '}')) k++;
                Emit(i, k, literals.Contains(s[i..k]) ? TokenKind.Constant : TokenKind.Variable);
                continue;
            }
            if (char.IsDigit(c))
            {
                int k = i + 1;
                while (k < s.Length && (char.IsLetterOrDigit(s[k]) || s[k] is '.' or '_')) k++;
                Emit(i, k, TokenKind.Constant);
                continue;
            }
            if (char.IsLetter(c) || c is '_' || c == '#' && !config && LineStart())
            {
                int k = i + 1;
                while (k < s.Length && (char.IsLetterOrDigit(s[k]) || s[k] == '_' || shell && s[k] == '-')) k++;
                var word = s[i..k];
                if (literals.Contains(word)) Emit(i, k, TokenKind.Constant);
                else if (keywords.Contains(word)) Emit(i, k, TokenKind.Keyword);
                else if (shell && word.Contains('-')) Emit(i, k, TokenKind.Function);
                else if (k < s.Length && s[k] == '(' && !config && !json) Emit(i, k, TokenKind.Function);
                else if (language.Types && !config && !json && char.IsUpper(c) && word.Any(char.IsLower)) Emit(i, k, TokenKind.Type);
                else i = k;
                continue;
            }
            i++;
        }
        if (s.Length > plain) output.Add(new(s[plain..], TokenKind.Plain));
    }

    private static void Markup(string s, List<CodeToken> output)
    {
        int i = 0;
        while (i < s.Length)
        {
            if (string.CompareOrdinal(s, i, "<!--", 0, 4) == 0)
            {
                int end = s.IndexOf("-->", i + 4, StringComparison.Ordinal);
                end = end < 0 ? s.Length : end + 3;
                output.Add(new(s[i..end], TokenKind.Comment));
                i = end;
                continue;
            }
            if (s[i] != '<')
            {
                int next = s.IndexOf('<', i);
                if (next < 0) next = s.Length;
                output.Add(new(s[i..next], TokenKind.Plain));
                i = next;
                continue;
            }

            int k = i + 1;
            while (k < s.Length && s[k] is '/' or '?' or '!') k++;
            output.Add(new(s[i..k], TokenKind.Plain));
            int start = k;
            while (k < s.Length && !char.IsWhiteSpace(s[k]) && s[k] is not ('>' or '/' or '<')) k++;
            output.Add(new(s[start..k], TokenKind.Tag));
            i = k;

            while (i < s.Length && s[i] != '>' && s[i] != '<')
            {
                if (s[i] is '"' or '\'')
                {
                    int end = s.IndexOf(s[i], i + 1);
                    end = end < 0 ? s.Length : end + 1;
                    output.Add(new(s[i..end], TokenKind.String));
                    i = end;
                }
                else if (char.IsLetter(s[i]) || s[i] is '_' or ':')
                {
                    int end = i + 1;
                    while (end < s.Length && (char.IsLetterOrDigit(s[end]) || s[end] is '_' or ':' or '-' or '.')) end++;
                    output.Add(new(s[i..end], TokenKind.Attribute));
                    i = end;
                }
                else
                {
                    output.Add(new(s[i].ToString(), TokenKind.Plain));
                    i++;
                }
            }
            if (i < s.Length && s[i] == '>')
            {
                output.Add(new(">", TokenKind.Plain));
                i++;
            }
        }
    }

    private static void Stylesheet(string s, List<CodeToken> output)
    {
        int i = 0, depth = 0;
        bool value = false;
        while (i < s.Length)
        {
            char c = s[i];
            int k = i + 1;
            var kind = TokenKind.Plain;
            if (c == '/' && k < s.Length && s[k] == '*')
            {
                int end = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                k = end < 0 ? s.Length : end + 2;
                kind = TokenKind.Comment;
            }
            else if (c is '"' or '\'')
            {
                int end = s.IndexOf(c, k);
                k = end < 0 ? s.Length : end + 1;
                kind = TokenKind.String;
            }
            else if (c == '{') { depth++; value = false; }
            else if (c == '}') { depth = Math.Max(0, depth - 1); value = false; }
            else if (c == ';') value = false;
            else if (c == ':' && depth > 0) value = true;
            else if (char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '#' or '@' or '$' or '%')
            {
                while (k < s.Length && (char.IsLetterOrDigit(s[k]) || s[k] is '-' or '_' or '%' or '.')) k++;
                kind = c == '@' ? TokenKind.Keyword
                    : value ? TokenKind.Constant
                    : depth == 0 ? TokenKind.Tag
                    : c is '$' ? TokenKind.Variable
                    : TokenKind.Attribute;
            }
            output.Add(new(s[i..k], kind));
            i = k;
        }
    }

    private static void DiffLines(string s, List<CodeToken> output)
    {
        foreach (var line in s.Split('\n'))
        {
            var kind = line.StartsWith('+') ? TokenKind.Inserted
                : line.StartsWith('-') ? TokenKind.Deleted
                : line.StartsWith("@@", StringComparison.Ordinal) ? TokenKind.Function
                : TokenKind.Plain;
            output.Add(new(line, kind));
            output.Add(new("\n", TokenKind.Plain));
        }
        if (output.Count > 0) output.RemoveAt(output.Count - 1);
    }
}
