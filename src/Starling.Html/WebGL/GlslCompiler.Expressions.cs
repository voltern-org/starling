// SPDX-License-Identifier: Apache-2.0
namespace Starling.Html.WebGL;

internal sealed partial class GlslCompiler
{
    /// <summary>
    /// A compiled expression. <see cref="Code"/> runs first. The value then
    /// sits at <see cref="Address"/> when that is set, else at
    /// <see cref="Offset"/>, and takes the components <see cref="Swizzle"/>
    /// names when that is set.
    /// </summary>
    private sealed class Expr
    {
        public required GlslType Type { get; init; }

        public int Offset { get; init; }

        public GlslOp? Code { get; init; }

        public Func<GlslMachine, int>? Address { get; init; }

        public int[]? Swizzle { get; init; }

        public bool Constant { get; init; }

        /// <summary>The variable an assignment through this expression writes, or null for an rvalue.</summary>
        public Variable? Root { get; init; }
    }

    private static GlslOp? Seq(GlslOp? first, GlslOp? second) =>
        first is null ? second : second is null ? first : m =>
        {
            first(m);
            second(m);
        };

    private Expr Result(GlslType type, int offset, GlslOp op, bool constant)
    {
        if (constant)
        {
            _eval.M = _memory;
            op(_eval);
            return new Expr { Type = type, Offset = offset, Constant = true };
        }

        return new Expr { Type = type, Offset = offset, Code = op };
    }

    /// <summary>The code and the fixed slot that hold the value of <paramref name="e"/>.</summary>
    private (GlslOp? Code, int Offset) Materialize(Expr e)
    {
        if (e.Address is null && e.Swizzle is null)
        {
            return (e.Code, e.Offset);
        }

        var slots = e.Type.Slots;
        var target = Alloc(slots);
        var (code, address, offset, swizzle) = (e.Code, e.Address, e.Offset, e.Swizzle);
        GlslOp op = m =>
        {
            code?.Invoke(m);
            var source = address?.Invoke(m) ?? offset;
            var memory = m.M;
            for (var k = 0; k < slots; k++)
            {
                memory[target + k] = memory[source + (swizzle is null ? k : swizzle[k])];
            }
        };
        var result = Result(e.Type, target, op, e.Constant);
        return (result.Code, target);
    }

    private Expr Literal(GlslType type, float value)
    {
        var slot = Alloc(1);
        _memory[slot] = value;
        return new Expr { Type = type, Offset = slot, Constant = true };
    }

    private Expr ParseExpression()
    {
        var expression = ParseAssignment();
        while (Accept(","))
        {
            var next = ParseAssignment();
            expression = new Expr
            {
                Type = next.Type,
                Offset = next.Offset,
                Code = Seq(expression.Code, next.Code),
                Address = next.Address,
                Swizzle = next.Swizzle,
                Constant = expression.Constant && next.Constant,
            };
        }

        return expression;
    }

    private Expr ParseAssignment()
    {
        var left = ParseConditional();
        var token = Peek;
        if (token.Kind != GlslTokenKind.Punct || token.Text is not ("=" or "+=" or "-=" or "*=" or "/="))
        {
            if (token.Kind == GlslTokenKind.Punct && token.Text is "%=" or "<<=" or ">>=" or "&=" or "|=" or "^=")
            {
                throw new GlslError(token.Line, $"'{token.Text}' is reserved in GLSL ES 1.00");
            }

            return left;
        }

        Next();
        RequireAssignable(left, token.Line);
        var right = ParseAssignment();
        var value = token.Text == "=" ? right : Arithmetic(token.Text[..1], ReadView(left), right, token.Line);
        if (!value.Type.Equals(left.Type) || left.Type.IsArray)
        {
            throw new GlslError(token.Line, $"cannot assign {value.Type} to {left.Type}");
        }

        return Store(left, value);
    }

    private void RequireAssignable(Expr target, int line)
    {
        if (target.Root is not { } root || !root.Writable(_fragment))
        {
            throw new GlslError(line, "l-value required");
        }

        if (target.Swizzle is { } swizzle && swizzle.Distinct().Count() != swizzle.Length)
        {
            throw new GlslError(line, "l-value swizzle repeats a component");
        }
    }

    // The value of an lvalue whose code already ran.
    private static Expr ReadView(Expr target) => new()
    {
        Type = target.Type,
        Offset = target.Offset,
        Address = target.Address,
        Swizzle = target.Swizzle,
    };

    private Expr Store(Expr target, Expr value)
    {
        var (valueCode, valueOffset) = Materialize(value);
        var (targetCode, address, offset, swizzle, slots) = (target.Code, target.Address, target.Offset, target.Swizzle, target.Type.Slots);
        _current?.Uses.Add(target.Root!);
        GlslOp op = m =>
        {
            targetCode?.Invoke(m);
            valueCode?.Invoke(m);
            var destination = address?.Invoke(m) ?? offset;
            var memory = m.M;
            for (var k = 0; k < slots; k++)
            {
                memory[destination + (swizzle is null ? k : swizzle[k])] = memory[valueOffset + k];
            }
        };
        return new Expr { Type = target.Type, Offset = offset, Address = address, Swizzle = swizzle, Code = op };
    }

    private Expr ParseConditional()
    {
        var condition = ParseBinary(0);
        if (!Peek.Is("?"))
        {
            return condition;
        }

        var line = Next().Line;
        RequireBool(condition, line);
        var then = ParseExpression();
        Expect(":");
        var otherwise = ParseAssignment();
        if (!then.Type.Equals(otherwise.Type) || then.Type.IsArray)
        {
            throw new GlslError(line, $"the branches of '?:' have different types {then.Type} and {otherwise.Type}");
        }

        var (conditionCode, conditionOffset) = Materialize(condition);
        var (thenCode, thenOffset) = Materialize(then);
        var (elseCode, elseOffset) = Materialize(otherwise);
        var slots = then.Type.Slots;
        var target = Alloc(slots);
        return Result(then.Type, target, m =>
        {
            conditionCode?.Invoke(m);
            if (m.M[conditionOffset] != 0)
            {
                thenCode?.Invoke(m);
                Array.Copy(m.M, thenOffset, m.M, target, slots);
            }
            else
            {
                elseCode?.Invoke(m);
                Array.Copy(m.M, elseOffset, m.M, target, slots);
            }
        }, condition.Constant && then.Constant && otherwise.Constant);
    }

    private static readonly string[][] Levels =
    [
        ["||"], ["^^"], ["&&"], ["==", "!="], ["<", ">", "<=", ">="], ["+", "-"], ["*", "/"],
    ];

    private Expr ParseBinary(int level)
    {
        if (level == Levels.Length)
        {
            return ParseUnary();
        }

        var left = ParseBinary(level + 1);
        while (true)
        {
            var token = Peek;
            if (token.Kind == GlslTokenKind.Punct && token.Text is "%" or "<<" or ">>" or "&" or "|" or "^")
            {
                throw new GlslError(token.Line, $"'{token.Text}' is reserved in GLSL ES 1.00");
            }

            if (token.Kind != GlslTokenKind.Punct || Array.IndexOf(Levels[level], token.Text) < 0)
            {
                return left;
            }

            Next();
            if (token.Text is "&&" or "||")
            {
                left = Logical(token.Text, left, ParseBinary(level + 1), token.Line);
                continue;
            }

            var right = ParseBinary(level + 1);
            left = token.Text switch
            {
                "^^" => Xor(left, right, token.Line),
                "==" or "!=" => Equality(token.Text == "==", left, right, token.Line),
                "<" or ">" or "<=" or ">=" => Relational(token.Text, left, right, token.Line),
                _ => Arithmetic(token.Text, left, right, token.Line),
            };
        }
    }

    private Expr Logical(string op, Expr left, Expr right, int line)
    {
        RequireBool(left, line);
        RequireBool(right, line);
        var (leftCode, leftOffset) = Materialize(left);
        var (rightCode, rightOffset) = Materialize(right);
        var target = Alloc(1);
        var and = op == "&&";
        return Result(GlslType.Bool, target, m =>
        {
            leftCode?.Invoke(m);
            var value = m.M[leftOffset] != 0;
            if (value == and)
            {
                rightCode?.Invoke(m);
                value = m.M[rightOffset] != 0;
            }

            m.M[target] = value ? 1 : 0;
        }, left.Constant && right.Constant);
    }

    private Expr Xor(Expr left, Expr right, int line)
    {
        RequireBool(left, line);
        RequireBool(right, line);
        return Componentwise(GlslType.Bool, [left, right], static (float a, float b) => (a != 0) != (b != 0) ? 1 : 0);
    }

    private Expr Equality(bool equal, Expr left, Expr right, int line)
    {
        if (!left.Type.Equals(right.Type) || left.Type.IsArray || left.Type.ContainsSampler || left.Type.Equals(GlslType.Void))
        {
            throw new GlslError(line, $"cannot compare {left.Type} with {right.Type}");
        }

        var (leftCode, leftOffset) = Materialize(left);
        var (rightCode, rightOffset) = Materialize(right);
        var slots = left.Type.Slots;
        var target = Alloc(1);
        return Result(GlslType.Bool, target, m =>
        {
            leftCode?.Invoke(m);
            rightCode?.Invoke(m);
            var same = true;
            for (var k = 0; k < slots && same; k++)
            {
                same = m.M[leftOffset + k] == m.M[rightOffset + k];
            }

            m.M[target] = same == equal ? 1 : 0;
        }, left.Constant && right.Constant);
    }

    private Expr Relational(string op, Expr left, Expr right, int line)
    {
        if (!left.Type.IsScalar || !left.Type.IsNumeric || !left.Type.Equals(right.Type))
        {
            throw new GlslError(line, $"'{op}' needs two int or two float scalars, not {left.Type} and {right.Type}");
        }

        Func<float, float, float> compare = op switch
        {
            "<" => static (a, b) => a < b ? 1 : 0,
            ">" => static (a, b) => a > b ? 1 : 0,
            "<=" => static (a, b) => a <= b ? 1 : 0,
            _ => static (a, b) => a >= b ? 1 : 0,
        };
        return Componentwise(GlslType.Bool, [left, right], compare);
    }

    // GLSL ES 1.00 §5.9: arithmetic on matching types, with a scalar applied
    // to each component, and linear algebra for '*' on matrices.
    private Expr Arithmetic(string op, Expr left, Expr right, int line)
    {
        var (a, b) = (left.Type, right.Type);
        if (!a.IsNumeric || !b.IsNumeric || a.Kind != b.Kind)
        {
            throw new GlslError(line, $"'{op}' cannot combine {a} and {b}");
        }

        if (op == "*" && (a.IsMatrix || b.IsMatrix) && !a.IsScalar && !b.IsScalar)
        {
            return LinearAlgebra(left, right, line);
        }

        GlslType type;
        if (a.Equals(b) || b.IsScalar)
        {
            type = a;
        }
        else if (a.IsScalar)
        {
            type = b;
        }
        else
        {
            throw new GlslError(line, $"'{op}' cannot combine {a} and {b}");
        }

        var (leftCode, l) = Materialize(left);
        var (rightCode, r) = Materialize(right);
        var code = Seq(leftCode, rightCode);
        var (slots, leftStep, rightStep) = (type.Slots, a.Slots == 1 ? 0 : 1, b.Slots == 1 ? 0 : 1);
        var target = Alloc(slots);
        var operation = op switch
        {
            "+" => Binary<Add>(code, l, leftStep, r, rightStep, target, slots),
            "-" => Binary<Subtract>(code, l, leftStep, r, rightStep, target, slots),
            "*" => Binary<Multiply>(code, l, leftStep, r, rightStep, target, slots),
            _ when a.Kind == GlslKind.Int => Binary<DivideInt>(code, l, leftStep, r, rightStep, target, slots),
            _ => Binary<Divide>(code, l, leftStep, r, rightStep, target, slots),
        };
        return Result(type, target, operation, left.Constant && right.Constant);
    }

    // Each operator is a struct, so the JIT compiles one loop per operator
    // with the operation inlined.
    private static GlslOp Binary<TOperator>(GlslOp? code, int l, int leftStep, int r, int rightStep, int target, int slots)
        where TOperator : struct, IBinaryOperator => m =>
    {
        code?.Invoke(m);
        var M = m.M;
        for (var k = 0; k < slots; k++)
        {
            M[target + k] = TOperator.Apply(M[l + k * leftStep], M[r + k * rightStep]);
        }
    };

    private interface IBinaryOperator
    {
        static abstract float Apply(float x, float y);
    }

    private readonly struct Add : IBinaryOperator
    {
        public static float Apply(float x, float y) => x + y;
    }

    private readonly struct Subtract : IBinaryOperator
    {
        public static float Apply(float x, float y) => x - y;
    }

    private readonly struct Multiply : IBinaryOperator
    {
        public static float Apply(float x, float y) => x * y;
    }

    private readonly struct Divide : IBinaryOperator
    {
        public static float Apply(float x, float y) => x / y;
    }

    private readonly struct DivideInt : IBinaryOperator
    {
        public static float Apply(float x, float y) => y == 0 ? 0 : MathF.Truncate(x / y);
    }

    private Expr LinearAlgebra(Expr left, Expr right, int line)
    {
        var (a, b) = (left.Type, right.Type);
        var (leftCode, l) = Materialize(left);
        var (rightCode, r) = Materialize(right);
        var code = Seq(leftCode, rightCode);
        var constant = left.Constant && right.Constant;
        if (a.IsMatrix && b.IsMatrix && a.Equals(b))
        {
            var n = a.Rows;
            var target = Alloc(n * n);
            return Result(a, target, m =>
            {
                code?.Invoke(m);
                var M = m.M;
                Span<float> result = stackalloc float[16];
                for (var c = 0; c < n; c++)
                {
                    for (var row = 0; row < n; row++)
                    {
                        var sum = 0f;
                        for (var k = 0; k < n; k++)
                        {
                            sum += M[l + k * n + row] * M[r + c * n + k];
                        }

                        result[c * n + row] = sum;
                    }
                }

                result[..(n * n)].CopyTo(M.AsSpan(target));
            }, constant);
        }

        if (a.IsMatrix && b.IsVector && a.Columns == b.Rows)
        {
            var n = a.Rows;
            var target = Alloc(n);
            return Result(b, target, m =>
            {
                code?.Invoke(m);
                var M = m.M;
                Span<float> result = stackalloc float[4];
                for (var row = 0; row < n; row++)
                {
                    var sum = 0f;
                    for (var c = 0; c < n; c++)
                    {
                        sum += M[l + c * n + row] * M[r + c];
                    }

                    result[row] = sum;
                }

                result[..n].CopyTo(M.AsSpan(target));
            }, constant);
        }

        if (a.IsVector && b.IsMatrix && a.Rows == b.Rows)
        {
            var n = b.Rows;
            var target = Alloc(n);
            return Result(a, target, m =>
            {
                code?.Invoke(m);
                var M = m.M;
                Span<float> result = stackalloc float[4];
                for (var c = 0; c < n; c++)
                {
                    var sum = 0f;
                    for (var row = 0; row < n; row++)
                    {
                        sum += M[l + row] * M[r + c * n + row];
                    }

                    result[c] = sum;
                }

                result[..n].CopyTo(M.AsSpan(target));
            }, constant);
        }

        throw new GlslError(line, $"'*' cannot combine {a} and {b}");
    }

    /// <summary>Applies <paramref name="f"/> to each component. A scalar
    /// operand applies to every component of the result.</summary>
    private Expr Componentwise(GlslType type, Expr[] operands, Func<float, float> f) => ComponentwiseCore(type, operands, f);

    private Expr Componentwise(GlslType type, Expr[] operands, Func<float, float, float> f) => ComponentwiseCore(type, operands, f);

    private Expr Componentwise(GlslType type, Expr[] operands, Func<float, float, float, float> f) => ComponentwiseCore(type, operands, f);

    private Expr ComponentwiseCore(GlslType type, Expr[] operands, Delegate f)
    {
        var count = operands.Length;
        var codes = new GlslOp?[count];
        var offsets = new int[count];
        var steps = new int[count];
        var constant = true;
        for (var i = 0; i < count; i++)
        {
            (codes[i], offsets[i]) = Materialize(operands[i]);
            steps[i] = operands[i].Type.Slots == 1 ? 0 : 1;
            constant &= operands[i].Constant;
        }

        var slots = type.Slots;
        var target = Alloc(slots);
        GlslOp? code = null;
        foreach (var operandCode in codes)
        {
            code = Seq(code, operandCode);
        }

        GlslOp op = f switch
        {
            Func<float, float> f1 => m =>
            {
                code?.Invoke(m);
                var M = m.M;
                for (var k = 0; k < slots; k++)
                {
                    M[target + k] = f1(M[offsets[0] + k * steps[0]]);
                }
            }
            ,
            Func<float, float, float> f2 => m =>
            {
                code?.Invoke(m);
                var M = m.M;
                for (var k = 0; k < slots; k++)
                {
                    M[target + k] = f2(M[offsets[0] + k * steps[0]], M[offsets[1] + k * steps[1]]);
                }
            }
            ,
            Func<float, float, float, float> f3 => m =>
            {
                code?.Invoke(m);
                var M = m.M;
                for (var k = 0; k < slots; k++)
                {
                    M[target + k] = f3(M[offsets[0] + k * steps[0]], M[offsets[1] + k * steps[1]], M[offsets[2] + k * steps[2]]);
                }
            }
            ,
            _ => throw new ArgumentException("Unsupported arity.", nameof(f)),
        };
        return Result(type, target, op, constant);
    }

    private Expr ParseUnary()
    {
        var token = Peek;
        if (token.Kind != GlslTokenKind.Punct)
        {
            return ParsePostfix();
        }

        switch (token.Text)
        {
            case "+":
                {
                    Next();
                    var operand = ParseUnary();
                    RequireNumeric(operand, token);
                    return operand.Root is null ? operand : new Expr { Type = operand.Type, Offset = operand.Offset, Code = operand.Code, Address = operand.Address, Swizzle = operand.Swizzle, Constant = operand.Constant };
                }

            case "-":
                {
                    Next();
                    var operand = ParseUnary();
                    RequireNumeric(operand, token);
                    return Componentwise(operand.Type, [operand], static (float x) => -x);
                }

            case "!":
                {
                    Next();
                    var operand = ParseUnary();
                    RequireBool(operand, token.Line);
                    return Componentwise(GlslType.Bool, [operand], static (float x) => x == 0 ? 1 : 0);
                }

            case "~":
                throw new GlslError(token.Line, "'~' is reserved in GLSL ES 1.00");
            case "++" or "--":
                {
                    Next();
                    var operand = ParseUnary();
                    RequireNumeric(operand, token);
                    RequireAssignable(operand, token.Line);
                    var one = Literal(operand.Type.ComponentType, 1);
                    return Store(operand, Arithmetic(token.Text[..1], ReadView(operand), one, token.Line));
                }
        }

        return ParsePostfix();
    }

    private static void RequireNumeric(Expr operand, GlslToken token)
    {
        if (!operand.Type.IsNumeric)
        {
            throw new GlslError(token.Line, $"'{token.Text}' needs a numeric operand, not {operand.Type}");
        }
    }

    private Expr ParsePostfix()
    {
        var expression = ParsePrimary();
        while (true)
        {
            var token = Peek;
            if (Accept("["))
            {
                var index = ParseExpression();
                Expect("]");
                expression = Index(expression, index, token.Line);
            }
            else if (Accept("."))
            {
                var name = Next();
                if (name.Kind != GlslTokenKind.Identifier)
                {
                    throw Unexpected("field name");
                }

                expression = Select(expression, name.Text, token.Line);
            }
            else if (token.Kind == GlslTokenKind.Punct && token.Text is "++" or "--")
            {
                Next();
                RequireNumeric(expression, token);
                RequireAssignable(expression, token.Line);
                var (oldCode, oldOffset) = Materialize(ReadView(expression));
                var saved = Alloc(expression.Type.Slots);
                var slots = expression.Type.Slots;
                var one = Literal(expression.Type.ComponentType, 1);
                var store = Store(new Expr { Type = expression.Type, Offset = expression.Offset, Address = expression.Address, Swizzle = expression.Swizzle, Root = expression.Root },
                    Arithmetic(token.Text[..1], new Expr { Type = expression.Type, Offset = saved }, one, token.Line));
                var targetCode = expression.Code;
                var storeCode = store.Code;
                expression = new Expr
                {
                    Type = expression.Type,
                    Offset = saved,
                    Code = m =>
                    {
                        targetCode?.Invoke(m);
                        oldCode?.Invoke(m);
                        Array.Copy(m.M, oldOffset, m.M, saved, slots);
                        storeCode!(m);
                    },
                };
            }
            else
            {
                return expression;
            }
        }
    }

    private Expr Index(Expr expression, Expr index, int line)
    {
        var type = expression.Type;
        if (!(type.IsArray || type.IsVector || type.IsMatrix))
        {
            throw new GlslError(line, $"cannot index {type}");
        }

        if (!index.Type.Equals(GlslType.Int))
        {
            throw new GlslError(line, "an index must be an int scalar");
        }

        if (expression.Swizzle is not null)
        {
            var (code, offset) = Materialize(expression);
            expression = new Expr { Type = type, Offset = offset, Code = code, Constant = expression.Constant };
        }

        var element = type.IndexedType;
        var size = element.Slots;
        var count = type.IsArray ? type.ArrayLength : type.IsMatrix ? type.Columns : type.Rows;
        if (index.Constant)
        {
            var value = (int)_memory[Materialize(index).Offset];
            if (value < 0 || value >= count)
            {
                throw new GlslError(line, $"index {value} is out of range for {type}");
            }

            return Offsetting(expression, value * size, element);
        }

        var (indexCode, indexOffset) = Materialize(index);
        var (baseAddress, baseOffset) = (expression.Address, expression.Offset);
        var last = count - 1;
        // Out-of-range indices clamp, so no shader reads or writes outside its own variable.
        return new Expr
        {
            Type = element,
            Code = Seq(expression.Code, indexCode),
            Address = m => (baseAddress?.Invoke(m) ?? baseOffset) + Math.Clamp((int)m.M[indexOffset], 0, last) * size,
            Root = expression.Root,
        };
    }

    private static Expr Offsetting(Expr expression, int offset, GlslType type)
    {
        var baseAddress = expression.Address;
        return new Expr
        {
            Type = type,
            Code = expression.Code,
            Offset = expression.Offset + offset,
            Address = baseAddress is null ? null : m => baseAddress(m) + offset,
            Constant = expression.Constant,
            Root = expression.Root,
        };
    }

    private Expr Select(Expr expression, string name, int line)
    {
        var type = expression.Type;
        if (type.Kind == GlslKind.Struct && !type.IsArray)
        {
            var field = type.Struct!.Field(name) ?? throw new GlslError(line, $"'{name}' is not a field of {type}");
            return Offsetting(expression, field.Offset, field.Type);
        }

        if (!type.IsVector)
        {
            throw new GlslError(line, $"cannot select '{name}' from {type}");
        }

        if (name.Length > 4)
        {
            throw new GlslError(line, $"illegal vector field selection '{name}'");
        }

        var components = new int[name.Length];
        var set = -1;
        for (var i = 0; i < name.Length; i++)
        {
            var (component, componentSet) = name[i] switch
            {
                'x' => (0, 0),
                'y' => (1, 0),
                'z' => (2, 0),
                'w' => (3, 0),
                'r' => (0, 1),
                'g' => (1, 1),
                'b' => (2, 1),
                'a' => (3, 1),
                's' => (0, 2),
                't' => (1, 2),
                'p' => (2, 2),
                'q' => (3, 2),
                _ => (-1, -1),
            };
            if (component < 0 || component >= type.Rows || (set >= 0 && set != componentSet))
            {
                throw new GlslError(line, $"illegal vector field selection '{name}'");
            }

            set = componentSet;
            components[i] = expression.Swizzle is { } inner ? inner[component] : component;
        }

        return new Expr
        {
            Type = GlslType.Vector(type.Kind, components.Length),
            Code = expression.Code,
            Offset = expression.Offset,
            Address = expression.Address,
            Swizzle = components,
            Constant = expression.Constant,
            Root = expression.Root,
        };
    }

    private Expr ParsePrimary()
    {
        var token = Next();
        switch (token.Kind)
        {
            case GlslTokenKind.Int:
                {
                    var value = GlslPreprocessor.ParseInt(token.Text, token.Line);
                    if (value > int.MaxValue)
                    {
                        throw new GlslError(token.Line, $"integer constant '{token.Text}' is too large");
                    }

                    return Literal(GlslType.Int, value);
                }

            case GlslTokenKind.Float:
                return Literal(GlslType.Float, ParseFloat(token.Text, token.Line));
            case GlslTokenKind.Punct when token.Text == "(":
                {
                    var inner = ParseExpression();
                    Expect(")");
                    return inner;
                }

            case GlslTokenKind.Identifier:
                break;
            default:
                _position--;
                throw Unexpected();
        }

        if (token.Text is "true" or "false")
        {
            return Literal(GlslType.Bool, token.Text == "true" ? 1 : 0);
        }

        if (BasicTypes.TryGetValue(token.Text, out var basic) || Lookup(token.Text) is StructSymbol)
        {
            if (!Peek.Is("("))
            {
                throw Unexpected("(");
            }

            var type = basic ?? ((StructSymbol)Lookup(token.Text)!).Type;
            return Construct(type, ParseArguments(), token.Line);
        }

        if (Peek.Is("("))
        {
            return Call(token.Text, ParseArguments(), token.Line);
        }

        if (Lookup(token.Text) is not VariableSymbol { Variable: var variable })
        {
            throw new GlslError(token.Line, $"'{token.Text}' is not declared");
        }

        _current?.Uses.Add(variable);
        return new Expr
        {
            Type = variable.Type,
            Offset = variable.Offset,
            Constant = variable.Storage == Storage.Const,
            Root = variable,
        };
    }

    private List<Expr> ParseArguments()
    {
        Expect("(");
        var arguments = new List<Expr>();
        if (Peek.Is("void") && PeekAt(1).Is(")"))
        {
            Next();
        }

        while (!Accept(")"))
        {
            if (arguments.Count > 0)
            {
                Expect(",");
            }

            arguments.Add(ParseAssignment());
        }

        return arguments;
    }

    // GLSL ES 1.00 §5.4: scalar, vector, matrix and structure constructors.
    private Expr Construct(GlslType type, List<Expr> arguments, int line)
    {
        if (type.Kind == GlslKind.Struct)
        {
            var fields = type.Struct!.Fields;
            if (arguments.Count != fields.Count || !arguments.Select(static a => a.Type).SequenceEqual(fields.Select(static f => f.Type)))
            {
                throw new GlslError(line, $"wrong arguments for constructor of {type}");
            }

            var pieces = arguments.Select(Materialize).ToArray();
            var target = Alloc(type.Slots);
            var offsets = fields.Select(static f => f.Offset).ToArray();
            var sizes = fields.Select(static f => f.Type.Slots).ToArray();
            return Result(type, target, m =>
            {
                for (var i = 0; i < pieces.Length; i++)
                {
                    pieces[i].Code?.Invoke(m);
                    Array.Copy(m.M, pieces[i].Offset, m.M, target + offsets[i], sizes[i]);
                }
            }, arguments.TrueForAll(static a => a.Constant));
        }

        if (type.IsSampler || type.Equals(GlslType.Void) || arguments.Count == 0)
        {
            throw new GlslError(line, $"cannot construct {type} from these arguments");
        }

        foreach (var argument in arguments)
        {
            if (!(argument.Type.IsScalar || argument.Type.IsVector || argument.Type.IsMatrix))
            {
                throw new GlslError(line, $"cannot construct {type} from {argument.Type}");
            }
        }

        var slots = type.Slots;
        var sources = new int[slots];
        var materialized = arguments.Select(Materialize).ToArray();
        if (arguments.Count == 1 && arguments[0].Type.IsScalar)
        {
            var source = materialized[0].Offset;
            for (var k = 0; k < slots; k++)
            {
                sources[k] = !type.IsMatrix || k / type.Rows == k % type.Rows ? source : _zero;
            }
        }
        else if (arguments.Count == 1 && arguments[0].Type.IsMatrix && type.IsMatrix)
        {
            var (from, n) = (materialized[0].Offset, arguments[0].Type.Rows);
            for (var c = 0; c < type.Columns; c++)
            {
                for (var r = 0; r < type.Rows; r++)
                {
                    sources[c * type.Rows + r] = c < n && r < n ? from + c * n + r : c == r ? _one : _zero;
                }
            }
        }
        else
        {
            var k = 0;
            for (var i = 0; i < arguments.Count; i++)
            {
                if (k == slots)
                {
                    throw new GlslError(line, $"too many arguments to constructor of {type}");
                }

                if (arguments[i].Type.IsMatrix && type.IsMatrix)
                {
                    throw new GlslError(line, "a matrix argument must be the only argument of a matrix constructor");
                }

                for (var j = 0; j < arguments[i].Type.Slots && k < slots; j++)
                {
                    sources[k++] = materialized[i].Offset + j;
                }
            }

            if (k < slots)
            {
                throw new GlslError(line, $"not enough data for constructor of {type}");
            }
        }

        var kind = type.Kind;
        var target2 = Alloc(slots);
        GlslOp? code = null;
        foreach (var (argumentCode, _) in materialized)
        {
            code = Seq(code, argumentCode);
        }

        return Result(type, target2, m =>
        {
            code?.Invoke(m);
            var M = m.M;
            for (var k = 0; k < slots; k++)
            {
                var value = M[sources[k]];
                M[target2 + k] = kind switch
                {
                    GlslKind.Int => MathF.Truncate(value),
                    GlslKind.Bool => value != 0 ? 1 : 0,
                    _ => value,
                };
            }
        }, arguments.TrueForAll(static a => a.Constant));
    }

    private Expr Call(string name, List<Expr> arguments, int line)
    {
        if (Lookup(name) is VariableSymbol)
        {
            throw new GlslError(line, $"'{name}' is not a function");
        }

        if (_functions.TryGetValue(name, out var overloads)
            && overloads.Find(f => f.Parameters.Select(static p => p.Type).SequenceEqual(arguments.Select(static a => a.Type))) is { } function)
        {
            return CallUser(function, arguments, line);
        }

        return Builtin(name, arguments, line)
            ?? throw new GlslError(line, $"no matching overload for '{name}({string.Join(", ", arguments.Select(static a => a.Type.Name))})'");
    }

    private Expr CallUser(Function function, List<Expr> arguments, int line)
    {
        _current?.Calls.Add(function);
        var count = arguments.Count;
        var inputs = new (GlslOp? Code, int Offset)[count];
        var outputs = new Expr?[count];
        for (var i = 0; i < count; i++)
        {
            var parameter = function.Parameters[i];
            if (parameter.Qualifier != ParameterQualifier.In)
            {
                RequireAssignable(arguments[i], line);
                outputs[i] = arguments[i];
            }

            inputs[i] = parameter.Qualifier == ParameterQualifier.Out ? (arguments[i].Code, -1) : Materialize(arguments[i]);
        }

        var parameterOffsets = function.Parameters.Select(static p => p.Offset).ToArray();
        var parameterSizes = function.Parameters.Select(static p => p.Type.Slots).ToArray();
        var writeBacks = new GlslOp?[count];
        for (var i = 0; i < count; i++)
        {
            if (outputs[i] is { } output)
            {
                var view = ReadView(output);
                writeBacks[i] = Store(new Expr { Type = view.Type, Offset = view.Offset, Address = view.Address, Swizzle = view.Swizzle, Root = output.Root },
                    new Expr { Type = output.Type, Offset = parameterOffsets[i] }).Code;
            }
        }

        var returnSlots = function.ReturnType.Slots;
        var target = Alloc(Math.Max(returnSlots, 1));
        var returnOffset = function.ReturnOffset;
        return new Expr
        {
            Type = function.ReturnType,
            Offset = target,
            Code = m =>
            {
                // Every argument lands in a slot of its own before any parameter
                // changes, so an argument that calls the same function is safe.
                var M = m.M;
                for (var i = 0; i < count; i++)
                {
                    inputs[i].Code?.Invoke(m);
                }

                for (var i = 0; i < count; i++)
                {
                    if (inputs[i].Offset >= 0)
                    {
                        Array.Copy(M, inputs[i].Offset, M, parameterOffsets[i], parameterSizes[i]);
                    }
                }

                function.Body!(m);
                for (var i = 0; i < count; i++)
                {
                    writeBacks[i]?.Invoke(m);
                }

                Array.Copy(M, returnOffset, M, target, returnSlots);
            },
        };
    }
}
