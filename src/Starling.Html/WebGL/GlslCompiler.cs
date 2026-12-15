// SPDX-License-Identifier: Apache-2.0
using System.Collections.Frozen;
using System.Globalization;

namespace Starling.Html.WebGL;

/// <summary>
/// Compiles GLSL ES 1.00 source, with the WebGL 1.0 §6 limits, to closures
/// over a flat array of float slots. It parses and generates code in one pass:
/// GLSL ES 1.00 needs every function and variable declared before use.
/// </summary>
internal sealed partial class GlslCompiler
{
    // WebGL 1.0: identifiers longer than 256 characters do not compile.
    private const int MaxIdentifierLength = 256;
    private const int MaxSlots = 1 << 20;
    private const int MaxLoopIterations = 1 << 22;

    private static readonly FrozenSet<string> Reserved = new[]
    {
        "asm", "class", "union", "enum", "typedef", "template", "this", "packed", "goto", "switch", "default", "inline", "noinline",
        "volatile", "public", "static", "extern", "external", "interface", "flat", "long", "short", "double", "half", "fixed", "unsigned",
        "superp", "input", "output", "hvec2", "hvec3", "hvec4", "dvec2", "dvec3", "dvec4", "fvec2", "fvec3", "fvec4", "sampler1D",
        "sampler3D", "sampler1DShadow", "sampler2DShadow", "sampler2DRect", "sampler3DRect", "sampler2DRectShadow", "sizeof", "cast",
        "namespace", "using",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, GlslType> BasicTypes = new Dictionary<string, GlslType>
    {
        ["void"] = GlslType.Void,
        ["float"] = GlslType.Float,
        ["int"] = GlslType.Int,
        ["bool"] = GlslType.Bool,
        ["vec2"] = GlslType.Vec2,
        ["vec3"] = GlslType.Vec3,
        ["vec4"] = GlslType.Vec4,
        ["ivec2"] = GlslType.Vector(GlslKind.Int, 2),
        ["ivec3"] = GlslType.Vector(GlslKind.Int, 3),
        ["ivec4"] = GlslType.Vector(GlslKind.Int, 4),
        ["bvec2"] = GlslType.Vector(GlslKind.Bool, 2),
        ["bvec3"] = GlslType.Vector(GlslKind.Bool, 3),
        ["bvec4"] = GlslType.Vector(GlslKind.Bool, 4),
        ["mat2"] = GlslType.Mat2,
        ["mat3"] = GlslType.Mat3,
        ["mat4"] = GlslType.Mat4,
        ["sampler2D"] = GlslType.Sampler2D,
        ["samplerCube"] = GlslType.SamplerCube,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private readonly List<GlslToken> _tokens;
    private readonly bool _fragment;
    private readonly GlslMachine _eval;
    private readonly List<Dictionary<string, Symbol>> _scopes = [];
    private readonly List<GlslVariable> _attributes = [];
    private readonly List<GlslVariable> _uniforms = [];
    private readonly List<GlslVariable> _varyings = [];
    private readonly Dictionary<string, List<Function>> _functions = new(StringComparer.Ordinal);
    private readonly Dictionary<Variable, GlslVariable> _interfaces = [];
    private readonly List<(int Offset, int Slots)> _writable = [];
    private float[] _memory = new float[256];
    private int _used;
    private int _position;
    private Function? _current;
    private bool _floatPrecision;
    private int _loopDepth;
    private bool _samples;
    private bool _derivatives;
    private readonly HashSet<string> _extensions;
    private readonly int _zero;
    private readonly int _one;
    private Variable? _depthRange;
    private int _fragDepth = -1;
    private readonly int _maxDrawBuffers;
    private Variable? _fragData;

    private GlslCompiler(List<GlslToken> tokens, bool fragment, HashSet<string> extensions, int maxDrawBuffers)
    {
        _tokens = tokens;
        _fragment = fragment;
        _extensions = extensions;
        _maxDrawBuffers = maxDrawBuffers;
        _eval = new GlslMachine(_memory);
        _zero = Alloc(1);
        _one = Alloc(1);
        _memory[_one] = 1;
        _scopes.Add(new Dictionary<string, Symbol>(StringComparer.Ordinal));
    }

    private enum Storage
    {
        Unknown,
        Local,
        Global,
        Const,
        Attribute,
        Uniform,
        Varying,
        Input,
        Output,
        Parameter,
        ConstParameter,
    }

    private enum ParameterQualifier
    {
        In,
        Out,
        InOut,
    }

    private abstract record Symbol;

    private sealed record VariableSymbol(Variable Variable) : Symbol;

    private sealed record StructSymbol(GlslType Type) : Symbol;

    private sealed class Variable(string name, GlslType type, int offset, Storage storage)
    {
        public string Name { get; } = name;

        public GlslType Type { get; } = type;

        public int Offset { get; } = offset;

        public Storage Storage { get; } = storage;

        public bool Writable(bool fragment) => Storage switch
        {
            Storage.Const or Storage.Attribute or Storage.Uniform or Storage.Input or Storage.ConstParameter => false,
            Storage.Varying => !fragment,
            _ => true,
        };
    }

    private sealed record Parameter(string Name, GlslType Type, ParameterQualifier Qualifier, bool Const, int Offset);

    private sealed class Function(string name, GlslType returnType, IReadOnlyList<Parameter> parameters, int returnOffset)
    {
        public string Name { get; } = name;

        public GlslType ReturnType { get; } = returnType;

        public IReadOnlyList<Parameter> Parameters { get; } = parameters;

        public int ReturnOffset { get; } = returnOffset;

        public GlslStatement? Body { get; set; }

        public HashSet<Variable> Uses { get; } = [];

        public HashSet<Function> Calls { get; } = [];
    }

    /// <summary>Compiles <paramref name="source"/>. <paramref name="extensions"/>
    /// names the GLSL extensions the context enabled, such as
    /// <c>GL_OES_standard_derivatives</c>. Gives the shader, or null and the log
    /// that says why it did not compile.</summary>
    public static GlslShader? Compile(string source, bool fragment, IReadOnlySet<string> extensions, out string log)
    {
        try
        {
            var (tokens, enabled) = GlslPreprocessor.Run(source, fragment, extensions.Contains);
            // WEBGL_draw_buffers: gl_MaxDrawBuffers follows the context, not
            // the #extension directive.
            var maxDrawBuffers = extensions.Contains("GL_EXT_draw_buffers") ? GlslLimits.MaxDrawBuffersWebGL : GlslLimits.MaxDrawBuffers;
            var compiler = new GlslCompiler(tokens, fragment, enabled, maxDrawBuffers);
            var shader = compiler.Run();
            log = "";
            return shader;
        }
        catch (GlslError error)
        {
            log = $"ERROR: 0:{error.Line}: {error.Message}\n";
            return null;
        }
    }

    private GlslShader Run()
    {
        var output = DeclareBuiltins();
        while (Peek.Kind != GlslTokenKind.End)
        {
            ParseExternalDeclaration();
        }

        var main = _functions.TryGetValue("main", out var mains) ? mains.Find(static f => f.Parameters.Count == 0) : null;
        if (main is not { Body: { } body } || !main.ReturnType.Equals(GlslType.Void))
        {
            throw new GlslError(Peek.Line, "missing function 'void main()'");
        }

        MarkUsed(main);
        foreach (var (variable, record) in _interfaces)
        {
            record.Used = Reachable(main).Any(f => f.Uses.Contains(variable));
        }

        return new GlslShader
        {
            Fragment = _fragment,
            Memory = _memory[.._used],
            Writable = Coalesce(_writable),
            Main = body,
            Attributes = _attributes,
            Uniforms = _uniforms,
            Varyings = _varyings,
            Output = output.Output,
            Special = output.Special,
            FrontFacing = output.FrontFacing,
            PointCoord = output.PointCoord,
            FragDepth = _fragDepth,
            DrawBuffers = _extensions.Contains("GL_EXT_draw_buffers"),
            WritesFragData = _fragData is { } fragData && Reachable(main).Any(f => f.Uses.Contains(fragData)),
            DepthRange = _depthRange is { } depthRange && Reachable(main).Any(f => f.Uses.Contains(depthRange)) ? depthRange.Offset : -1,
            Samples = _samples,
            Derivatives = _derivatives,
        };
    }

    // GLSL ES 1.00 §6.1: recursion is not allowed, and every function that
    // main can reach must have a body.
    private void MarkUsed(Function main)
    {
        var state = new Dictionary<Function, bool>();

        void Visit(Function function)
        {
            if (state.TryGetValue(function, out var done))
            {
                if (!done)
                {
                    throw new GlslError(Peek.Line, $"recursive call to function '{function.Name}'");
                }

                return;
            }

            if (function.Body is null)
            {
                throw new GlslError(Peek.Line, $"function '{function.Name}' has no definition");
            }

            state[function] = false;
            foreach (var callee in function.Calls)
            {
                Visit(callee);
            }

            state[function] = true;
        }

        Visit(main);
    }

    private static HashSet<Function> Reachable(Function main)
    {
        var seen = new HashSet<Function>();
        var stack = new Stack<Function>();
        stack.Push(main);
        while (stack.Count > 0)
        {
            var function = stack.Pop();
            if (seen.Add(function))
            {
                foreach (var callee in function.Calls)
                {
                    stack.Push(callee);
                }
            }
        }

        return seen;
    }

    private (int Output, int Special, int FrontFacing, int PointCoord) DeclareBuiltins()
    {
        // The minimums of GLSL ES 1.00 §7.4, raised to what this renderer supports.
        foreach (var (name, value) in GlslLimits.Constants)
        {
            var slot = Alloc(1);
            _memory[slot] = name == "gl_MaxDrawBuffers" ? _maxDrawBuffers : value;
            Declare(name, new Variable(name, GlslType.Int, slot, Storage.Const), 0, builtin: true);
        }

        var depthRangeType = GlslType.OfStruct(new GlslStruct("gl_DepthRangeParameters",
            [new GlslField("near", GlslType.Float, 0), new GlslField("far", GlslType.Float, 1), new GlslField("diff", GlslType.Float, 2)]));
        _depthRange = new Variable("gl_DepthRange", depthRangeType, Alloc(3), Storage.Uniform);
        Declare("gl_DepthRange", _depthRange, 0, builtin: true);
        if (!_fragment)
        {
            var position = DeclareBuiltin("gl_Position", GlslType.Vec4, Storage.Output);
            var pointSize = DeclareBuiltin("gl_PointSize", GlslType.Float, Storage.Output);
            _memory[pointSize] = 1;
            return (position, pointSize, -1, -1);
        }

        var fragCoord = DeclareBuiltin("gl_FragCoord", GlslType.Vec4, Storage.Input);
        var frontFacing = DeclareBuiltin("gl_FrontFacing", GlslType.Bool, Storage.Input);
        var pointCoord = DeclareBuiltin("gl_PointCoord", GlslType.Vec2, Storage.Input);
        // gl_FragColor shares its slots with gl_FragData[0]. With
        // #extension GL_EXT_draw_buffers, gl_FragData has gl_MaxDrawBuffers
        // elements (WEBGL_draw_buffers).
        var fragDataType = GlslType.ArrayOf(GlslType.Vec4, _extensions.Contains("GL_EXT_draw_buffers") ? _maxDrawBuffers : GlslLimits.MaxDrawBuffers);
        _fragData = new Variable("gl_FragData", fragDataType, Alloc(fragDataType.Slots), Storage.Output);
        Declare("gl_FragData", _fragData, 0, builtin: true);
        var fragColor = _fragData.Offset;
        Declare("gl_FragColor", new Variable("gl_FragColor", GlslType.Vec4, fragColor, Storage.Output), 0, builtin: true);
        if (_extensions.Contains("GL_EXT_frag_depth"))
        {
            _fragDepth = DeclareBuiltin("gl_FragDepthEXT", GlslType.Float, Storage.Output);
        }

        return (fragColor, fragCoord, frontFacing, pointCoord);
    }

    private int DeclareBuiltin(string name, GlslType type, Storage storage)
    {
        var variable = new Variable(name, type, Alloc(type.Slots), storage);
        Declare(name, variable, 0, builtin: true);
        return variable.Offset;
    }

    private int Alloc(int slots)
    {
        if (_used + slots > MaxSlots)
        {
            throw new GlslError(Peek.Line, "the shader needs too much memory");
        }

        if (_used + slots > _memory.Length)
        {
            Array.Resize(ref _memory, Math.Max(_memory.Length * 2, _used + slots));
            _eval.M = _memory;
        }

        var offset = _used;
        _used += slots;
        return offset;
    }

    private GlslToken Peek => _tokens[_position];

    private GlslToken PeekAt(int ahead) => _tokens[Math.Min(_position + ahead, _tokens.Count - 1)];

    private GlslToken Next()
    {
        var token = _tokens[_position];
        if (token.Kind != GlslTokenKind.End)
        {
            _position++;
        }

        return token;
    }

    private bool Accept(string text)
    {
        if (Peek.Is(text))
        {
            _position++;
            return true;
        }

        return false;
    }

    private GlslToken Expect(string text)
    {
        if (!Peek.Is(text))
        {
            throw Unexpected(text);
        }

        return Next();
    }

    private GlslError Unexpected(string? expected = null)
    {
        var token = Peek;
        var found = token.Kind == GlslTokenKind.End ? "end of source" : $"'{token.Text}'";
        return new GlslError(token.Line, expected is null ? $"syntax error: unexpected {found}" : $"syntax error: expected '{expected}' but found {found}");
    }

    private string ExpectIdentifier()
    {
        var token = Peek;
        if (token.Kind != GlslTokenKind.Identifier || IsKeyword(token.Text))
        {
            throw Unexpected("identifier");
        }

        Next();
        CheckName(token.Text, token.Line);
        return token.Text;
    }

    private static bool IsKeyword(string text) => BasicTypes.ContainsKey(text) || Reserved.Contains(text) || text is
        "attribute" or "const" or "uniform" or "varying" or "break" or "continue" or "do" or "for" or "while" or "if" or "else"
        or "in" or "out" or "inout" or "true" or "false" or "lowp" or "mediump" or "highp" or "precision" or "invariant"
        or "discard" or "return" or "struct";

    private void CheckName(string name, int line)
    {
        if (Reserved.Contains(name))
        {
            throw new GlslError(line, $"'{name}' is a reserved keyword");
        }

        if (name.Length > MaxIdentifierLength)
        {
            throw new GlslError(line, "identifier is longer than 256 characters");
        }

        // GLSL ES 1.00 §3.8 reserves gl_; WebGL 1.0 reserves webgl_ and _webgl_.
        if (name.StartsWith("gl_", StringComparison.Ordinal) || name.StartsWith("webgl_", StringComparison.Ordinal) || name.StartsWith("_webgl_", StringComparison.Ordinal))
        {
            throw new GlslError(line, $"identifier '{name}' uses a reserved prefix");
        }
    }

    private void PushScope() => _scopes.Add(new Dictionary<string, Symbol>(StringComparer.Ordinal));

    private void PopScope() => _scopes.RemoveAt(_scopes.Count - 1);

    private Symbol? Lookup(string name)
    {
        for (var i = _scopes.Count - 1; i >= 0; i--)
        {
            if (_scopes[i].TryGetValue(name, out var symbol))
            {
                return symbol;
            }
        }

        return null;
    }

    private void Declare(string name, Variable variable, int line, bool builtin = false)
    {
        if (!builtin && (_scopes[^1].ContainsKey(name) || (_scopes.Count == 1 && _functions.ContainsKey(name))))
        {
            throw new GlslError(line, $"redefinition of '{name}'");
        }

        _scopes[^1][name] = new VariableSymbol(variable);
        if (variable.Writable(_fragment))
        {
            _writable.Add((variable.Offset, variable.Type.Slots));
        }
    }

    private static (int Offset, int Slots)[] Coalesce(List<(int Offset, int Slots)> ranges)
    {
        var merged = new List<(int Offset, int Slots)>();
        foreach (var (offset, slots) in ranges.OrderBy(static r => r.Offset))
        {
            if (merged.Count > 0 && merged[^1].Offset + merged[^1].Slots >= offset)
            {
                var last = merged[^1];
                merged[^1] = (last.Offset, Math.Max(last.Slots, offset + slots - last.Offset));
            }
            else
            {
                merged.Add((offset, slots));
            }
        }

        return [.. merged];
    }

    private bool StartsType(GlslToken token) =>
        token.Kind == GlslTokenKind.Identifier && (BasicTypes.ContainsKey(token.Text) || token.Text == "struct" || Lookup(token.Text) is StructSymbol);

    private static bool IsPrecision(GlslToken token) => token.Text is "lowp" or "mediump" or "highp";

    // A type specifier: a basic type, a structure name or a structure definition.
    private GlslType ParseTypeSpecifier()
    {
        var token = Peek;
        if (token.Kind == GlslTokenKind.Identifier && BasicTypes.TryGetValue(token.Text, out var basic))
        {
            Next();
            return basic;
        }

        if (token.Is("struct"))
        {
            return ParseStruct();
        }

        if (token.Kind == GlslTokenKind.Identifier && Lookup(token.Text) is StructSymbol structure)
        {
            Next();
            return structure.Type;
        }

        throw Unexpected("type");
    }

    private GlslType ParseStruct()
    {
        var line = Expect("struct").Line;
        var name = Peek.Kind == GlslTokenKind.Identifier && !Peek.Is("{") ? ExpectIdentifier() : "";
        Expect("{");
        var fields = new List<GlslField>();
        var offset = 0;
        while (!Accept("}"))
        {
            var precision = false;
            if (IsPrecision(Peek))
            {
                Next();
                precision = true;
            }

            var memberLine = Peek.Line;
            if (Peek.Is("struct"))
            {
                throw new GlslError(memberLine, "embedded structure definitions are not allowed");
            }

            var type = ParseTypeSpecifier();
            RequirePrecision(type, precision, memberLine);
            do
            {
                var fieldLine = Peek.Line;
                var fieldName = ExpectIdentifier();
                var fieldType = ParseArraySuffix(type);
                if (fieldType.Equals(GlslType.Void))
                {
                    throw new GlslError(fieldLine, "invalid structure member type");
                }

                if (fields.Exists(f => f.Name == fieldName))
                {
                    throw new GlslError(fieldLine, $"duplicate field name '{fieldName}'");
                }

                fields.Add(new GlslField(fieldName, fieldType, offset));
                offset += fieldType.Slots;
            }
            while (Accept(","));

            Expect(";");
        }

        if (fields.Count == 0)
        {
            throw new GlslError(line, "a structure needs at least one member");
        }

        var result = GlslType.OfStruct(new GlslStruct(name, fields));
        if (name.Length > 0)
        {
            if (_scopes[^1].ContainsKey(name))
            {
                throw new GlslError(line, $"redefinition of '{name}'");
            }

            _scopes[^1][name] = new StructSymbol(result);
        }

        return result;
    }

    private GlslType ParseArraySuffix(GlslType type)
    {
        if (!Peek.Is("["))
        {
            return type;
        }

        var line = Next().Line;
        var size = ParseConditional();
        Expect("]");
        if (!size.Constant || !size.Type.Equals(GlslType.Int))
        {
            throw new GlslError(line, "array size must be a constant integer expression");
        }

        var length = (int)_memory[Materialize(size).Offset];
        if (length <= 0)
        {
            throw new GlslError(line, "array size must be greater than zero");
        }

        if (type.IsArray)
        {
            throw new GlslError(line, "arrays of arrays are not allowed");
        }

        return GlslType.ArrayOf(type, length);
    }

    // GLSL ES 1.00 §4.5.3: the fragment language has no default precision for float.
    private void RequirePrecision(GlslType type, bool qualified, int line)
    {
        var element = type.IsArray ? type.Element! : type;
        if (_fragment && !qualified && !_floatPrecision && element.Kind == GlslKind.Float)
        {
            throw new GlslError(line, "no precision specified for (float)");
        }
    }

    private void ParseExternalDeclaration()
    {
        if (Accept(";"))
        {
            return;
        }

        if (ParseDeclaration(global: true) is not null)
        {
            throw new GlslError(Peek.Line, "global initializers must be constant");
        }
    }

    /// <summary>Parses a declaration. Gives the code that initializes local
    /// variables, or null when it has none.</summary>
    private GlslStatement? ParseDeclaration(bool global)
    {
        var line = Peek.Line;
        if (Accept("precision"))
        {
            if (!IsPrecision(Next()))
            {
                throw new GlslError(line, "expected a precision qualifier");
            }

            var precisionType = ParseTypeSpecifier();
            if (!(precisionType.Equals(GlslType.Float) || precisionType.Equals(GlslType.Int) || precisionType.IsSampler))
            {
                throw new GlslError(line, "precision statements apply only to float, int and sampler types");
            }

            if (precisionType.Equals(GlslType.Float))
            {
                _floatPrecision = true;
            }

            Expect(";");
            return null;
        }

        var invariant = Accept("invariant");
        if (invariant && Peek.Kind == GlslTokenKind.Identifier && !StartsType(Peek) && !Peek.Is("varying") && !IsPrecision(Peek))
        {
            if (!global)
            {
                throw new GlslError(line, "invariant declarations must be global");
            }

            do
            {
                var name = Next().Text;
                if (Lookup(name) is not VariableSymbol { Variable.Storage: Storage.Varying or Storage.Output })
                {
                    throw new GlslError(line, $"'{name}' cannot be invariant");
                }
            }
            while (Accept(","));

            Expect(";");
            return null;
        }

        var storage = global ? Storage.Global : Storage.Local;
        if (Accept("const"))
        {
            storage = Storage.Const;
        }
        else if (Peek.Is("attribute") || Peek.Is("uniform") || Peek.Is("varying"))
        {
            var qualifier = Next().Text;
            if (!global)
            {
                throw new GlslError(line, $"'{qualifier}' variables must be global");
            }

            storage = qualifier switch
            {
                "attribute" => Storage.Attribute,
                "uniform" => Storage.Uniform,
                _ => Storage.Varying,
            };
            if (storage == Storage.Attribute && _fragment)
            {
                throw new GlslError(line, "attributes are only allowed in vertex shaders");
            }
        }

        if (invariant && storage != Storage.Varying)
        {
            throw new GlslError(line, "only varyings can be invariant");
        }

        var precision = false;
        if (IsPrecision(Peek))
        {
            Next();
            precision = true;
        }

        var type = ParseTypeSpecifier();
        if (Accept(";"))
        {
            if (type.Kind != GlslKind.Struct)
            {
                throw new GlslError(line, "declaration declares nothing");
            }

            return null;
        }

        if (global && Peek.Kind == GlslTokenKind.Identifier && PeekAt(1).Is("("))
        {
            if (storage != Storage.Global || invariant)
            {
                throw new GlslError(line, "functions cannot have storage qualifiers");
            }

            ParseFunction(type, precision, line);
            return null;
        }

        CheckStorageType(storage, type, line);
        RequirePrecision(type, precision, line);
        var statements = new List<GlslStatement>();
        do
        {
            var nameLine = Peek.Line;
            var name = ExpectIdentifier();
            var declared = ParseArraySuffix(type);
            if (declared.Equals(GlslType.Void))
            {
                throw new GlslError(nameLine, $"'{name}' cannot have type void");
            }

            if (declared.IsArray && storage is Storage.Attribute or Storage.Const)
            {
                throw new GlslError(nameLine, $"'{name}': this qualifier cannot be used with arrays");
            }

            var variable = new Variable(name, declared, Alloc(declared.Slots), storage);
            if (Accept("="))
            {
                if (declared.IsArray || storage is Storage.Attribute or Storage.Uniform or Storage.Varying)
                {
                    throw new GlslError(nameLine, $"'{name}' cannot have an initializer");
                }

                var initializer = ParseAssignment();
                if (!initializer.Type.Equals(declared))
                {
                    throw new GlslError(nameLine, $"cannot initialize '{name}' of type {declared} with {initializer.Type}");
                }

                if ((storage is Storage.Const or Storage.Global) && !initializer.Constant)
                {
                    throw new GlslError(nameLine, $"initializer of '{name}' must be a constant expression");
                }

                var (code, offset) = Materialize(initializer);
                // A local runs its initializer each time control reaches the
                // declaration, as in a loop body or a second call.
                if (storage is Storage.Const or Storage.Global)
                {
                    Array.Copy(_memory, offset, _memory, variable.Offset, declared.Slots);
                }
                else
                {
                    var (target, slots) = (variable.Offset, declared.Slots);
                    statements.Add(m =>
                    {
                        code?.Invoke(m);
                        Array.Copy(m.M, offset, m.M, target, slots);
                        return GlslFlow.Next;
                    });
                }
            }
            else if (storage == Storage.Const)
            {
                throw new GlslError(nameLine, $"'{name}': const variables need an initializer");
            }

            Declare(name, variable, nameLine);
            if (storage is Storage.Attribute or Storage.Uniform or Storage.Varying)
            {
                var record = new GlslVariable(name, declared, variable.Offset) { Invariant = invariant };
                (storage switch { Storage.Attribute => _attributes, Storage.Uniform => _uniforms, _ => _varyings }).Add(record);
                _interfaces[variable] = record;
            }
        }
        while (Accept(","));

        Expect(";");
        return statements.Count switch
        {
            0 => null,
            1 => statements[0],
            _ => Block(statements),
        };
    }

    // GLSL ES 1.00 §4.3.3 to §4.3.5: the types each storage qualifier allows.
    private static void CheckStorageType(Storage storage, GlslType type, int line)
    {
        var floating = type.Kind == GlslKind.Float && type.Struct is null;
        switch (storage)
        {
            case Storage.Attribute when !floating:
                throw new GlslError(line, "attributes must have a float, vector or matrix type");
            case Storage.Varying when !floating:
                throw new GlslError(line, "varyings must have a float, vector or matrix type");
            case Storage.Local or Storage.Global or Storage.Const when type.ContainsSampler:
                throw new GlslError(line, "samplers must be uniforms or function parameters");
        }
    }

    private void ParseFunction(GlslType returnType, bool precision, int line)
    {
        var name = ExpectIdentifier();
        if (returnType.IsArray || returnType.ContainsSampler)
        {
            throw new GlslError(line, $"function '{name}' cannot return {returnType}");
        }

        if (!returnType.Equals(GlslType.Void))
        {
            RequirePrecision(returnType, precision, line);
        }

        Expect("(");
        var parameters = new List<(string? Name, GlslType Type, ParameterQualifier Qualifier, bool Const)>();
        if (Peek.Is("void") && PeekAt(1).Is(")"))
        {
            Next();
        }

        while (!Peek.Is(")"))
        {
            if (parameters.Count > 0)
            {
                Expect(",");
            }

            var parameterLine = Peek.Line;
            var isConst = Accept("const");
            var qualifier = Accept("out") ? ParameterQualifier.Out : Accept("inout") ? ParameterQualifier.InOut : Accept("in") ? ParameterQualifier.In : ParameterQualifier.In;
            if (isConst && qualifier != ParameterQualifier.In)
            {
                throw new GlslError(parameterLine, "const parameters must be input parameters");
            }

            var parameterPrecision = false;
            if (IsPrecision(Peek))
            {
                Next();
                parameterPrecision = true;
            }

            var type = ParseTypeSpecifier();
            string? parameterName = null;
            if (Peek.Kind == GlslTokenKind.Identifier && !Peek.Is(","))
            {
                parameterName = ExpectIdentifier();
            }

            type = ParseArraySuffix(type);
            if (type.Equals(GlslType.Void))
            {
                throw new GlslError(parameterLine, "parameters cannot have type void");
            }

            if (type.ContainsSampler && qualifier != ParameterQualifier.In)
            {
                throw new GlslError(parameterLine, "samplers can only be input parameters");
            }

            RequirePrecision(type, parameterPrecision, parameterLine);
            parameters.Add((parameterName, type, qualifier, isConst));
        }

        Expect(")");
        var overloads = _functions.TryGetValue(name, out var list) ? list : _functions[name] = [];
        var function = overloads.Find(f => f.Parameters.Select(static p => p.Type).SequenceEqual(parameters.Select(static p => p.Type)));
        if (function is null)
        {
            if (Lookup(name) is not null && _scopes[0].ContainsKey(name))
            {
                throw new GlslError(line, $"redefinition of '{name}'");
            }

            var declared = parameters.Select(p => new Parameter(p.Name ?? "", p.Type, p.Qualifier, p.Const, Alloc(p.Type.Slots))).ToList();
            function = new Function(name, returnType, declared, Alloc(Math.Max(returnType.Slots, 1)));
            overloads.Add(function);
        }
        else if (!function.ReturnType.Equals(returnType) || !function.Parameters.Select(static p => p.Qualifier).SequenceEqual(parameters.Select(static p => p.Qualifier)))
        {
            throw new GlslError(line, $"function '{name}' does not match its earlier declaration");
        }

        if (Accept(";"))
        {
            return;
        }

        if (function.Body is not null)
        {
            throw new GlslError(line, $"function '{name}' already has a body");
        }

        if (name == "main" && (parameters.Count > 0 || !returnType.Equals(GlslType.Void)))
        {
            throw new GlslError(line, "main must be 'void main()'");
        }

        PushScope();
        for (var i = 0; i < parameters.Count; i++)
        {
            var parameter = function.Parameters[i];
            if (parameters[i].Name is { } parameterName)
            {
                Declare(parameterName, new Variable(parameterName, parameter.Type, parameter.Offset, parameters[i].Const ? Storage.ConstParameter : Storage.Parameter), line);
            }
        }

        _current = function;
        Expect("{");
        var body = ParseStatements();
        _current = null;
        PopScope();
        function.Body = body;
    }

    private GlslStatement ParseStatements()
    {
        var statements = new List<GlslStatement>();
        while (!Accept("}"))
        {
            if (Peek.Kind == GlslTokenKind.End)
            {
                throw Unexpected("}");
            }

            if (ParseStatement() is { } statement)
            {
                statements.Add(statement);
            }
        }

        return Block(statements);
    }

    private static GlslStatement Block(List<GlslStatement> list)
    {
        var statements = list.ToArray();
        return m =>
        {
            foreach (var statement in statements)
            {
                var flow = statement(m);
                if (flow != GlslFlow.Next)
                {
                    return flow;
                }

                if (m.Discarded)
                {
                    return GlslFlow.Discard;
                }
            }

            return GlslFlow.Next;
        };
    }

    private GlslStatement? ParseStatement()
    {
        var token = Peek;
        if (Accept("{"))
        {
            PushScope();
            var block = ParseStatements();
            PopScope();
            return block;
        }

        if (Accept(";"))
        {
            return null;
        }

        switch (token.Text)
        {
            case "if" when token.Kind == GlslTokenKind.Identifier:
                return ParseIf();
            case "for" when token.Kind == GlslTokenKind.Identifier:
                return ParseFor();
            case "while" or "do" when token.Kind == GlslTokenKind.Identifier:
                throw new GlslError(token.Line, $"'{token.Text}' loops are not allowed in WebGL 1 shaders (GLSL ES 1.00 Appendix A)");
            case "break" or "continue" when token.Kind == GlslTokenKind.Identifier:
                {
                    Next();
                    Expect(";");
                    if (_loopDepth == 0)
                    {
                        throw new GlslError(token.Line, $"'{token.Text}' outside a loop");
                    }

                    var flow = token.Text == "break" ? GlslFlow.Break : GlslFlow.Continue;
                    return _ => flow;
                }

            case "discard" when token.Kind == GlslTokenKind.Identifier:
                Next();
                Expect(";");
                if (!_fragment)
                {
                    throw new GlslError(token.Line, "'discard' is only allowed in fragment shaders");
                }

                return static m =>
                {
                    m.Discarded = true;
                    return GlslFlow.Discard;
                };
            case "return" when token.Kind == GlslTokenKind.Identifier:
                return ParseReturn();
        }

        if (IsDeclarationStart())
        {
            return ParseDeclaration(global: false);
        }

        var expression = ParseExpression();
        Expect(";");
        var code = expression.Code;
        return code is null ? null : m =>
        {
            code(m);
            return GlslFlow.Next;
        };
    }

    private bool IsDeclarationStart()
    {
        var token = Peek;
        if (token.Kind != GlslTokenKind.Identifier)
        {
            return false;
        }

        if (token.Text is "const" or "precision" or "invariant" or "struct" or "attribute" or "uniform" or "varying" || IsPrecision(token))
        {
            return true;
        }

        // A type followed by '(' starts a constructor call, not a declaration.
        return StartsType(token) && !PeekAt(1).Is("(");
    }

    private GlslStatement ParseReturn()
    {
        var line = Next().Line;
        var function = _current!;
        if (Accept(";"))
        {
            if (!function.ReturnType.Equals(GlslType.Void))
            {
                throw new GlslError(line, "non-void function must return a value");
            }

            return static _ => GlslFlow.Return;
        }

        var value = ParseExpression();
        Expect(";");
        if (!value.Type.Equals(function.ReturnType))
        {
            throw new GlslError(line, $"function returns {function.ReturnType}, not {value.Type}");
        }

        var (code, offset) = Materialize(value);
        var (target, slots) = (function.ReturnOffset, value.Type.Slots);
        return m =>
        {
            code?.Invoke(m);
            Array.Copy(m.M, offset, m.M, target, slots);
            return m.Discarded ? GlslFlow.Discard : GlslFlow.Return;
        };
    }

    private GlslStatement ParseIf()
    {
        var line = Next().Line;
        Expect("(");
        var condition = ParseExpression();
        Expect(")");
        RequireBool(condition, line);
        var (code, offset) = Materialize(condition);
        var then = ParseScopedStatement();
        var otherwise = Accept("else") ? ParseScopedStatement() : null;
        return m =>
        {
            code?.Invoke(m);
            if (m.M[offset] != 0)
            {
                return then?.Invoke(m) ?? GlslFlow.Next;
            }

            return otherwise?.Invoke(m) ?? GlslFlow.Next;
        };
    }

    private GlslStatement? ParseScopedStatement()
    {
        PushScope();
        var statement = ParseStatement();
        PopScope();
        return statement;
    }

    // GLSL ES 1.00 Appendix A §4: a for loop has one loop index of type int
    // or float, initialized with a constant, compared with a constant and
    // changed by a constant step.
    private GlslStatement ParseFor()
    {
        var line = Next().Line;
        Expect("(");
        PushScope();
        if (!IsDeclarationStart() || Peek.Is("const"))
        {
            throw new GlslError(line, "the for loop must declare its loop index (GLSL ES 1.00 Appendix A)");
        }

        var declarationStart = _position;
        var initialize = ParseDeclaration(global: false);
        var indexName = FindDeclaredName(declarationStart);
        var index = indexName is not null && Lookup(indexName) is VariableSymbol { Variable: var variable } ? variable : null;
        if (index is null || !(index.Type.Equals(GlslType.Int) || index.Type.Equals(GlslType.Float)))
        {
            throw new GlslError(line, "the loop index must be a single int or float (GLSL ES 1.00 Appendix A)");
        }

        if (!Peek.Is(index.Name) || PeekAt(1).Text is not ("<" or ">" or "<=" or ">=" or "==" or "!="))
        {
            throw new GlslError(line, "the loop condition must compare the loop index (GLSL ES 1.00 Appendix A)");
        }

        var condition = ParseExpression();
        RequireBool(condition, line);
        Expect(";");
        var stepStart = _position;
        var step = Peek.Is(")") ? null : ParseExpression();
        if (step is null || !IsLoopStep(stepStart, index.Name))
        {
            throw new GlslError(line, "the loop must step its index by a constant (GLSL ES 1.00 Appendix A)");
        }

        Expect(")");
        _loopDepth++;
        var body = ParseScopedStatement();
        _loopDepth--;
        PopScope();
        var (conditionCode, conditionOffset) = Materialize(condition);
        var stepCode = step.Code;
        return m =>
        {
            initialize?.Invoke(m);
            while (true)
            {
                conditionCode?.Invoke(m);
                if (m.M[conditionOffset] == 0 || ++m.Iterations > MaxLoopIterations)
                {
                    return GlslFlow.Next;
                }

                var flow = body?.Invoke(m) ?? GlslFlow.Next;
                if (flow is GlslFlow.Return or GlslFlow.Discard)
                {
                    return flow;
                }

                if (flow == GlslFlow.Break)
                {
                    return GlslFlow.Next;
                }

                stepCode?.Invoke(m);
            }
        };
    }

    private string? FindDeclaredName(int start)
    {
        for (var i = start; i < _position - 1; i++)
        {
            if (_tokens[i].Kind == GlslTokenKind.Identifier && _tokens[i + 1].Is("="))
            {
                return _tokens[i].Text;
            }
        }

        return null;
    }

    private bool IsLoopStep(int start, string index)
    {
        var tokens = _tokens.GetRange(start, _position - start);
        return tokens switch
        {
            [var a, var b] when (a.Is(index) && (b.Is("++") || b.Is("--"))) || ((a.Is("++") || a.Is("--")) && b.Is(index)) => true,
            [var a, var b, ..] when a.Is(index) && (b.Is("+=") || b.Is("-=")) => true,
            _ => false,
        };
    }

    private static void RequireBool(Expr expression, int line)
    {
        if (!expression.Type.Equals(GlslType.Bool))
        {
            throw new GlslError(line, $"expected a boolean expression, not {expression.Type}");
        }
    }

    internal static float ParseFloat(string text, int line) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new GlslError(line, $"invalid floating-point constant '{text}'");
}

/// <summary>The implementation limits that the built-in constants of GLSL ES
/// 1.00 §7.4 and <c>getParameter</c> report.</summary>
internal static class GlslLimits
{
    public const int MaxVertexAttribs = 16;
    public const int MaxVertexUniformVectors = 256;
    public const int MaxVaryingVectors = 15;
    public const int MaxVertexTextureImageUnits = 4;
    public const int MaxCombinedTextureImageUnits = 16;
    public const int MaxTextureImageUnits = 8;
    public const int MaxFragmentUniformVectors = 224;
    public const int MaxDrawBuffers = 1;

    // WEBGL_draw_buffers: MAX_DRAW_BUFFERS_WEBGL and MAX_COLOR_ATTACHMENTS_WEBGL.
    public const int MaxDrawBuffersWebGL = 4;

    public static readonly (string Name, int Value)[] Constants =
    [
        ("gl_MaxVertexAttribs", MaxVertexAttribs),
        ("gl_MaxVertexUniformVectors", MaxVertexUniformVectors),
        ("gl_MaxVaryingVectors", MaxVaryingVectors),
        ("gl_MaxVertexTextureImageUnits", MaxVertexTextureImageUnits),
        ("gl_MaxCombinedTextureImageUnits", MaxCombinedTextureImageUnits),
        ("gl_MaxTextureImageUnits", MaxTextureImageUnits),
        ("gl_MaxFragmentUniformVectors", MaxFragmentUniformVectors),
        ("gl_MaxDrawBuffers", MaxDrawBuffers),
    ];
}
