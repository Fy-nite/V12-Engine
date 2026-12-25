using System;
using System.Collections.Generic;
using System.IO;
using V12.Rendering;

namespace V12.Core.Rendering;

/// <summary>
/// Derives shader reflection (parameters and texture slots, in declaration
/// order) from canonical V12 surface GLSL <c>uniform</c> declarations, so a
/// <c>.v12shader</c> manifest never has to duplicate them by hand.
///
/// This is a strict token scan over the canonical subset only — comments and
/// preprocessor lines are skipped, uniforms inside functions, structs and
/// initializer <c>= vec4(...)</c> expressions are not declarations, and any
/// declaration form the reflection model cannot express (uniform blocks,
/// arrays, <c>layout(...)</c>, sampler types other than <c>sampler2D</c>) is
/// rejected with a line number instead of being silently misread.
/// </summary>
internal static class GlslUniformScanner
{
    public sealed record Result(
        IReadOnlyList<ShaderParameter> Parameters,
        IReadOnlyList<ShaderTextureSlot> Textures);

    public static Result Scan(string source, string uri)
    {
        var cursor = new Cursor(source, uri);
        var parameters = new List<ShaderParameter>();
        var textures = new List<ShaderTextureSlot>();
        var names = new HashSet<string>(StringComparer.Ordinal);

        int depth = 0;
        while (true)
        {
            cursor.SkipTrivia();
            if (cursor.End)
                break;

            char c = cursor.Peek;
            if (c == '{')
            {
                depth++;
                cursor.Next();
                continue;
            }
            if (c == '}')
            {
                depth--;
                if (depth < 0)
                    cursor.Fail("unbalanced braces.");
                cursor.Next();
                continue;
            }
            if (!IsIdentStart(c))
            {
                cursor.Next();
                continue;
            }

            string ident = cursor.ReadIdent(out int identLine);
            if (depth != 0)
                continue;

            if (ident == "layout")
            {
                cursor.SkipTrivia();
                if (!cursor.End && cursor.Peek == '(')
                    cursor.FailAt(identLine, "'layout(...)' qualifiers are not part of canonical V12 GLSL; declare uniforms plainly.");
                continue;
            }
            if (ident != "uniform")
                continue;

            ParseDeclaration(cursor, identLine, parameters, textures, names);
        }

        if (depth != 0)
            cursor.Fail("unbalanced braces.");

        return new Result(parameters, textures);
    }

    private static void ParseDeclaration(
        Cursor cursor,
        int uniformLine,
        List<ShaderParameter> parameters,
        List<ShaderTextureSlot> textures,
        HashSet<string> names)
    {
        cursor.SkipTrivia();
        string type = cursor.ReadIdent(out int typeLine);
        if (type is "lowp" or "mediump" or "highp")
        {
            cursor.SkipTrivia();
            type = cursor.ReadIdent(out typeLine);
        }
        if (type.Length == 0)
            cursor.FailAt(uniformLine, "expected a uniform type after 'uniform'.");

        cursor.SkipTrivia();
        if (!cursor.End && cursor.Peek == '{')
            cursor.FailAt(typeLine, "uniform blocks are not part of canonical V12 GLSL; declare uniforms individually.");

        MaterialValueKind kind;
        bool isTexture;
        switch (type)
        {
            case "sampler2D": kind = MaterialValueKind.Texture; isTexture = true; break;
            case "bool": kind = MaterialValueKind.Bool; isTexture = false; break;
            case "int": kind = MaterialValueKind.Int; isTexture = false; break;
            case "float": kind = MaterialValueKind.Float; isTexture = false; break;
            case "vec2": kind = MaterialValueKind.Vector2; isTexture = false; break;
            case "vec3": kind = MaterialValueKind.Vector3; isTexture = false; break;
            case "vec4": kind = MaterialValueKind.Vector4; isTexture = false; break;
            case "mat4": kind = MaterialValueKind.Matrix4x4; isTexture = false; break;
            default:
                cursor.FailAt(typeLine,
                    $"uniform type '{type}' cannot be reflected in canonical V12 GLSL (supported: bool, int, float, vec2, vec3, vec4, mat4, sampler2D).");
                return;
        }

        while (true)
        {
            cursor.SkipTrivia();
            string name = cursor.ReadIdent(out int nameLine);
            if (name.Length == 0)
                cursor.FailAt(uniformLine, $"expected a declarator name after 'uniform {type}'.");
            if (!names.Add(name))
                cursor.FailAt(nameLine, $"duplicate uniform name '{name}'.");

            cursor.SkipTrivia();
            if (!cursor.End && cursor.Peek == '[')
                cursor.FailAt(nameLine, $"uniform array '{name}' cannot be reflected in canonical V12 GLSL v1.");

            if (isTexture)
                textures.Add(new ShaderTextureSlot(name, textures.Count));
            else
                parameters.Add(new ShaderParameter(name, parameters.Count, kind));

            cursor.SkipTrivia();
            if (cursor.End)
                cursor.FailAt(uniformLine, $"unterminated declaration of '{name}'.");
            if (cursor.Peek == '=')
            {
                cursor.Next();
                SkipInitializer(cursor, uniformLine);
            }

            cursor.SkipTrivia();
            if (cursor.End)
                cursor.FailAt(uniformLine, $"unterminated declaration of '{name}'.");
            if (cursor.Peek == ',')
            {
                cursor.Next();
                continue;
            }
            if (cursor.Peek == ';')
            {
                cursor.Next();
                return;
            }
            cursor.Fail($"expected ',' or ';' after declarator '{name}'.");
        }
    }

    /// <summary>Skips an initializer expression up to (not past) the top-level ',' or ';'.</summary>
    private static void SkipInitializer(Cursor cursor, int line)
    {
        int nesting = 0;
        while (!cursor.End)
        {
            if (nesting == 0 && cursor.Peek is ',' or ';')
                return;

            if (cursor.TrySkipComment())
                continue;

            char c = cursor.Next(out _);
            switch (c)
            {
                case '(' or '[' or '{': nesting++; break;
                case ')' or ']' or '}':
                    if (nesting == 0)
                        cursor.FailAt(line, "unbalanced delimiters in uniform initializer.");
                    nesting--;
                    break;
            }
        }
        cursor.FailAt(line, "unterminated uniform initializer.");
    }

    private static bool IsIdentStart(char c) => char.IsLetter(c) || c == '_';

    private sealed class Cursor
    {
        private readonly string _source;
        private readonly string _uri;
        private int _pos;
        private int _line = 1;
        private bool _lineOnlyWhite = true;

        public Cursor(string source, string uri)
        {
            _source = source;
            _uri = uri;
        }

        public bool End => _pos >= _source.Length;
        public char Peek => _source[_pos];

        public char Next(out int line)
        {
            line = _line;
            char c = _source[_pos++];
            if (c == '\n')
            {
                _line++;
                _lineOnlyWhite = true;
            }
            else if (c is not (' ' or '\t' or '\r'))
            {
                _lineOnlyWhite = false;
            }
            return c;
        }

        public void Next() => Next(out _);

        public string ReadIdent(out int line)
        {
            line = _line;
            if (End || !IsIdentStart(Peek))
                return string.Empty;
            int start = _pos;
            while (!End && (char.IsLetterOrDigit(Peek) || Peek == '_'))
                Next();
            return _source.Substring(start, _pos - start);
        }

        public void SkipTrivia()
        {
            while (!End)
            {
                char c = Peek;
                if (c is ' ' or '\t' or '\r' or '\n')
                {
                    Next();
                    continue;
                }
                if (c == '#' && _lineOnlyWhite)
                {
                    // Preprocessor line: never a uniform declaration.
                    while (!End && Peek != '\n')
                        Next();
                    continue;
                }
                if (!TrySkipComment())
                    return;
            }
        }

        public bool TrySkipComment()
        {
            if (End || Peek != '/')
                return false;

            if (_pos + 1 < _source.Length && _source[_pos + 1] == '/')
            {
                while (!End && Peek != '\n')
                    Next();
                return true;
            }
            if (_pos + 1 < _source.Length && _source[_pos + 1] == '*')
            {
                int startLine = _line;
                Next();
                Next();
                while (!End)
                {
                    if (Peek == '*' && _pos + 1 < _source.Length && _source[_pos + 1] == '/')
                    {
                        Next();
                        Next();
                        return true;
                    }
                    Next();
                }
                FailAt(startLine, "unterminated block comment.");
            }
            return false;
        }

        public void Fail(string message) => FailAt(_line, message);

        public void FailAt(int line, string message)
            => throw new InvalidDataException(
                $"Shader manifest '{_uri}' GLSL line {line}: {message}");
    }
}
