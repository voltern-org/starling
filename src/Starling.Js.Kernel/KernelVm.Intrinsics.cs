// SPDX-License-Identifier: Apache-2.0
using System.Runtime.CompilerServices;
using Starling.Js.Bytecode;

namespace Starling.Js.Kernel;

/// <summary>Slots of the objects every VM has. The collector treats each as a root.</summary>
internal static class Intrinsic
{
    public const int ObjectPrototype = 0;
    public const int FunctionPrototype = 1;
    public const int ArrayPrototype = 2;
    public const int ArrayIteratorPrototype = 3;
    public const int ErrorPrototype = 4;
    public const int TypeErrorPrototype = 5;
    public const int RangeErrorPrototype = 6;
    public const int ReferenceErrorPrototype = 7;
    public const int Global = 8;

    /// <summary>The original <c>Array.prototype[Symbol.iterator]</c>.</summary>
    public const int ArrayValues = 9;

    /// <summary>The original <c>next</c> of an array iterator.</summary>
    public const int ArrayIteratorNext = 10;

    /// <summary>Always Undefined: the slot a handle to a missing argument reads.</summary>
    public const int Undefined = 11;
    public const int Count = 12;
}

/// <summary>How the interpreter calls a native function cell.</summary>
internal enum NativeBehavior : long
{
    /// <summary>A kernel function: <c>(vm, args, argc)</c> with the receiver at <c>args[-1]</c>.</summary>
    Plain = 0,

    /// <summary><c>Function.prototype.call</c>. The interpreter calls the receiver instead.</summary>
    FunctionCall = 1,

    /// <summary>A kernel function that <c>new</c> may call. It makes its own result.</summary>
    Constructor = 2,

    /// <summary>A host function: it takes a <see cref="CallContext"/>.</summary>
    Host = 3,
}

// The objects a VM starts with, and the opcodes that reach for them: globals,
// closures, construction, classes and for-of.
public sealed unsafe partial class KernelVm
{
    private const byte FunctionInlineCapacity = 2;
    private const byte GlobalInlineCapacity = 8;

    private Shape _literalShape = null!;
    private Shape _arrayShape = null!;
    private Shape _functionShape = null!;
    private Shape _nativeShape = null!;
    private Shape _iteratorShape = null!;
    private byte* _global;
    private int _valueAtom;
    private int _doneAtom;

    // The shape of a function whose own `prototype` is at the offset below.
    private uint _prototypeShapeId = ShapeTable.NoShape;
    private int _prototypeOffset;

    private void InitializeIntrinsics()
    {
        _valueAtom = Atoms.Intern("value");
        _doneAtom = Atoms.Intern("done");

        // Each object goes into its root slot before the next allocation.
        var objectPrototype = AllocateObject(_shapes.Root(Value.Null, CellKind.Object, ObjectInlineCapacity));
        _intrinsics[Intrinsic.ObjectPrototype] = Value.FromCell(objectPrototype);
        _literalShape = RootShape(_intrinsics[Intrinsic.ObjectPrototype], CellKind.Object, ObjectInlineCapacity);

        _intrinsics[Intrinsic.FunctionPrototype] = Value.FromCell(AllocateObject(_literalShape));
        _functionShape = RootShape(_intrinsics[Intrinsic.FunctionPrototype], CellKind.Function, FunctionInlineCapacity);
        _nativeShape = RootShape(_intrinsics[Intrinsic.FunctionPrototype], CellKind.NativeFunction, 0);

        _intrinsics[Intrinsic.ArrayPrototype] = Value.FromCell(AllocateObject(_literalShape));
        _arrayShape = RootShape(_intrinsics[Intrinsic.ArrayPrototype], CellKind.Array, 0);

        _intrinsics[Intrinsic.ArrayIteratorPrototype] = Value.FromCell(AllocateObject(_literalShape));
        _iteratorShape = RootShape(_intrinsics[Intrinsic.ArrayIteratorPrototype], CellKind.ArrayIterator, 0);

        _intrinsics[Intrinsic.ErrorPrototype] = Value.FromCell(AllocateObject(_literalShape));
        DefineErrorPrototype(Intrinsic.ErrorPrototype, "Error");
        DefineErrorPrototype(Intrinsic.TypeErrorPrototype, "TypeError");
        DefineErrorPrototype(Intrinsic.RangeErrorPrototype, "RangeError");
        DefineErrorPrototype(Intrinsic.ReferenceErrorPrototype, "ReferenceError");

        _global = AllocateObject(RootShape(_intrinsics[Intrinsic.ObjectPrototype], CellKind.Object, GlobalInlineCapacity));
        _intrinsics[Intrinsic.Global] = Value.FromCell(_global);

        DefineNative(Intrinsic.FunctionPrototype, Atoms.Intern("call"), &FunctionCallEntry, NativeBehavior.FunctionCall);
        DefineNative(Intrinsic.ArrayPrototype, Atoms.Intern("push"), &ArrayPush, NativeBehavior.Plain);
        _intrinsics[Intrinsic.ArrayValues] =
            DefineNative(Intrinsic.ArrayPrototype, AtomTable.SymbolIterator, &ArrayValues, NativeBehavior.Plain);
        _intrinsics[Intrinsic.ArrayIteratorNext] =
            DefineNative(Intrinsic.ArrayIteratorPrototype, AtomTable.Next, &ArrayIteratorNext, NativeBehavior.Plain);

        var mark = _handleTop;
        var array = Protect(DefineNative(Intrinsic.Global, Atoms.Intern("Array"), &ArrayConstruct, NativeBehavior.Constructor));
        DefineOwn((*array).AsCell, AtomTable.Prototype, _intrinsics[Intrinsic.ArrayPrototype], 0);
        DefineOwn(_intrinsics[Intrinsic.ArrayPrototype].AsCell, AtomTable.Constructor, *array, Shape.Writable | Shape.Configurable);

        var math = Protect(Value.FromCell(AllocateObject(_literalShape)));
        DefineOwn(_global, Atoms.Intern("Math"), *math, Shape.Writable | Shape.Configurable);
        var round = Protect(Value.FromCell(NewNative(&MathRound, NativeBehavior.Plain)));
        DefineOwn((*math).AsCell, Atoms.Intern("round"), *round, Shape.Writable | Shape.Configurable);
        _handleTop = mark;
    }

    private void DefineErrorPrototype(int intrinsic, string name)
    {
        var mark = _handleTop;
        if (intrinsic != Intrinsic.ErrorPrototype)
        {
            var shape = RootShape(_intrinsics[Intrinsic.ErrorPrototype], CellKind.Object, ObjectInlineCapacity);
            _intrinsics[intrinsic] = Value.FromCell(AllocateObject(shape));
        }

        var text = Protect(Value.FromCell(NewString(name)));
        DefineOwn(_intrinsics[intrinsic].AsCell, AtomTable.Name, *text, Shape.Writable | Shape.Configurable);
        _handleTop = mark;
    }

    /// <summary>Defines a native function on an intrinsic object and returns the function.</summary>
    private Value DefineNative(int holder, int atom, delegate* managed<KernelVm, Value*, int, Value> entry, NativeBehavior behavior)
    {
        var mark = _handleTop;
        var native = Protect(Value.FromCell(NewNative(entry, behavior)));
        DefineOwn(_intrinsics[holder].AsCell, atom, *native, Shape.Writable | Shape.Configurable);
        _handleTop = mark;

        // The holder is a root and now refers to the function.
        return *native;
    }

    private static Value FunctionCallEntry(KernelVm vm, Value* args, int argc) =>
        throw new InvalidOperationException("The interpreter calls the receiver of Function.prototype.call itself.");

    private static Value ArrayConstruct(KernelVm vm, Value* args, int argc)
    {
        var array = vm.NewArray();

        // The receiver slot is on the VM stack, so it roots the array while its elements grow.
        args[-1] = Value.FromCell(array);
        if (argc == 1 && args[0].IsNumber)
        {
            var length = args[0].AsNumber;
            if (!(length >= 0) || length > uint.MaxValue || length != Math.Floor(length))
            {
                throw vm.RangeError("Invalid array length");
            }

            if (length > MaxElements)
            {
                throw new KernelUnsupportedException("An array of this size is outside the kernel subset.");
            }

            var count = (uint)length;
            if (count > 0)
            {
                vm.GrowElements(array, count);
            }

            // GrowElements filled the new elements with holes.
            *(uint*)(array + Cell.ArrayLength) = count;
            return args[-1];
        }

        for (var i = 0; i < argc; i++)
        {
            vm.ArrayAppend(array, args[i]);
        }

        return args[-1];
    }

    private static Value ArrayPush(KernelVm vm, Value* args, int argc)
    {
        var receiver = args[-1];
        if (!Cell.Is(receiver, CellKind.Array))
        {
            throw new KernelUnsupportedException("Array.prototype.push on a receiver that is not an array is outside the kernel subset.");
        }

        var array = receiver.AsCell;
        for (var i = 0; i < argc; i++)
        {
            vm.ArrayAppend(array, args[i]);
        }

        return Value.FromUInt32(*(uint*)(array + Cell.ArrayLength));
    }

    private static Value ArrayValues(KernelVm vm, Value* args, int argc)
    {
        if (!Cell.Is(args[-1], CellKind.Array))
        {
            throw new KernelUnsupportedException("An array iterator over a receiver that is not an array is outside the kernel subset.");
        }

        return Value.FromCell(vm.NewArrayIterator(args[-1]));
    }

    private static Value ArrayIteratorNext(KernelVm vm, Value* args, int argc)
    {
        var receiver = args[-1];
        if (!Cell.Is(receiver, CellKind.ArrayIterator))
        {
            throw vm.TypeError("The receiver is not an array iterator");
        }

        var done = !StepArrayIterator(receiver.AsCell, out var element);
        var mark = vm._handleTop;
        var elementSlot = vm.Protect(element);
        var result = vm.Protect(Value.FromCell(vm.AllocateObject(vm._literalShape)));
        vm.DefineOwn((*result).AsCell, vm._valueAtom, *elementSlot);
        vm.DefineOwn((*result).AsCell, vm._doneAtom, Value.FromBoolean(done));
        vm._handleTop = mark;
        return *result;
    }

    private static Value MathRound(KernelVm vm, Value* args, int argc)
    {
        var number = argc > 0 ? ToNumber(args[0]) : double.NaN;
        if (!double.IsFinite(number) || number == 0)
        {
            return Value.FromUntrustedDouble(number);
        }

        var floor = Math.Floor(number);
        var rounded = number - floor >= 0.5 ? floor + 1 : floor;
        return Value.FromNumber(rounded == 0 && number < 0 ? -0.0 : rounded);
    }

    /// <summary>The caller roots <paramref name="target"/>.</summary>
    private byte* NewArrayIterator(Value target)
    {
        var iterator = AllocateObject(_iteratorShape);
        Cell.Field(iterator, Cell.IteratorTarget) = target;
        *(ulong*)(iterator + Cell.IteratorIndex) = 0;
        return iterator;
    }

    /// <summary>Gives the next element of an array iterator. False when the iterator is done.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool StepArrayIterator(byte* iterator, out Value element)
    {
        var target = Cell.Field(iterator, Cell.IteratorTarget);
        if (Cell.Is(target, CellKind.Array))
        {
            var array = target.AsCell;
            var index = *(uint*)(iterator + Cell.IteratorIndex);

            // An index below the length is below the capacity of the elements cell.
            if (index < *(uint*)(array + Cell.ArrayLength))
            {
                element = ((Value*)(Cell.Field(array, Cell.ArrayElements).AsCell + Cell.ValuesItems))[index];
                if (element.IsHole)
                {
                    element = Value.Undefined;
                }

                *(uint*)(iterator + Cell.IteratorIndex) = index + 1;
                return true;
            }

            // A finished iterator stays finished when the array grows later.
            Cell.Field(iterator, Cell.IteratorTarget) = Value.Undefined;
        }

        element = Value.Undefined;
        return false;
    }

    /// <summary>Makes the record of a for-of loop. The caller roots <paramref name="iterable"/>.</summary>
    private Value GetIterator(Value iterable)
    {
        if (iterable.IsNullish)
        {
            throw TypeError($"{(iterable.IsNull ? "null" : "undefined")} is not iterable");
        }

        // Only an array with the original iterator method and the original next
        // method takes the path in ForOfStep, as in the engine.
        if (!Cell.Is(iterable, CellKind.Array)
            || GetProperty(iterable, AtomTable.SymbolIterator) != _intrinsics[Intrinsic.ArrayValues])
        {
            throw new KernelUnsupportedException("A for-of loop over anything but an array is outside the kernel subset.");
        }

        var mark = _handleTop;
        var iterator = Protect(Value.FromCell(NewArrayIterator(iterable)));
        var next = Protect(GetProperty(*iterator, AtomTable.Next));
        if (*next != _intrinsics[Intrinsic.ArrayIteratorNext])
        {
            throw new KernelUnsupportedException("A replaced array iterator next method is outside the kernel subset.");
        }

        var record = AllocateCell(Cell.ForOfSize, CellKind.ForOfRecord);
        Cell.Field(record, Cell.ForOfIterator) = *iterator;
        Cell.Field(record, Cell.ForOfNext) = *next;
        *(long*)(record + Cell.ForOfDone) = 0;
        _handleTop = mark;
        return Value.FromCell(record);
    }

    /// <summary>Closes the iterator of a for-of loop that ends early. The
    /// caller roots <paramref name="record"/>.</summary>
    private void CloseIterator(Value record, bool afterThrow)
    {
        if (!Cell.Is(record, CellKind.ForOfRecord))
        {
            throw new InvalidOperationException("IteratorCloseFinally needs a for-of record.");
        }

        if (*(long*)(record.AsCell + Cell.ForOfDone) != 0)
        {
            return;
        }

        *(long*)(record.AsCell + Cell.ForOfDone) = 1;
        var iterator = Cell.Field(record.AsCell, Cell.ForOfIterator);
        var method = GetProperty(iterator, AtomTable.Return);
        if (method.IsNullish)
        {
            return;
        }

        if (!afterThrow)
        {
            CallFunction(method, iterator, null, 0);
            return;
        }

        // The throw in flight wins over an error from the return method.
        var mark = _handleTop;
        var thrown = Protect(_pendingException);
        try
        {
            CallFunction(method, iterator, null, 0);
        }
        catch (JsThrowSignal)
        {
        }

        _pendingException = *thrown;
        _handleTop = mark;
    }

    private Value LoadGlobalSlow(int atom, InlineCache* cache, out bool isGetter, out Value getter)
    {
        isGetter = false;
        getter = Value.Undefined;
        var shape = ShapeOf(_global);
        if (shape.TryLookup(atom, out var slot, out var flags))
        {
            var address = SlotAddress(_global, shape, slot);
            if ((flags & Shape.Accessor) != 0)
            {
                getter = Cell.Field((*address).AsCell, Cell.AccessorGetter);
                isGetter = !getter.IsUndefined;
                return Value.Undefined;
            }

            // The global object only gains properties, and each one changes its
            // shape. So while the shape matches, the slot is where it was.
            cache->ShapeId = shape.Id;
            cache->Slot = address;
            return *address;
        }

        for (var prototype = shape.Prototype; prototype.IsCell;)
        {
            var holderShape = ShapeOf(prototype.AsCell);
            if (holderShape.TryLookup(atom, out slot, out flags))
            {
                if ((flags & Shape.Accessor) != 0)
                {
                    throw new KernelUnsupportedException("An accessor above the global object is outside the kernel subset.");
                }

                return *SlotAddress(prototype.AsCell, holderShape, slot);
            }

            prototype = holderShape.Prototype;
        }

        throw ReferenceError($"{Atoms.NameOf(atom)} is not defined");
    }

    /// <summary>The caller roots <paramref name="value"/>.</summary>
    private void StoreGlobalSlow(int atom, Value value, InlineCache* cache, bool strict)
    {
        var shape = ShapeOf(_global);
        if (!shape.TryLookup(atom, out var slot, out var flags))
        {
            if (strict)
            {
                throw ReferenceError($"{Atoms.NameOf(atom)} is not defined");
            }

            AddProperty(_global, shape, atom, Shape.DefaultData, value);
            return;
        }

        var address = SlotAddress(_global, shape, slot);
        if ((flags & Shape.Accessor) != 0)
        {
            CallSetter(*address, Value.FromCell(_global), value, atom, strict);
            return;
        }

        if ((flags & Shape.Writable) == 0)
        {
            if (strict)
            {
                throw TypeError($"Cannot assign to read only property '{Atoms.NameOf(atom)}'");
            }

            return;
        }

        *address = value;
        cache->ShapeId = shape.Id;
        cache->Slot = address;
    }

    private void DeclareGlobal(int atom)
    {
        var shape = ShapeOf(_global);
        if (!shape.TryLookup(atom, out _, out _))
        {
            AddProperty(_global, shape, atom, Shape.Writable | Shape.Enumerable, Value.Undefined);
        }
    }

    private void InstantiateGlobals(GlobalDecls declarations)
    {
        if (declarations.LetNames.Length > 0 || declarations.ConstNames.Length > 0 || declarations.AnnexBFnNames.Length > 0)
        {
            throw new KernelUnsupportedException("A global let, const or block-level function declaration is outside the kernel subset.");
        }

        // The code that follows stores each function. No global here is
        // read-only, so a function can always take its name.
        foreach (var name in declarations.FuncNames)
        {
            DeclareGlobal(Atoms.Intern(name));
        }

        foreach (var name in declarations.VarNames)
        {
            DeclareGlobal(Atoms.Intern(name));
        }
    }

    private byte* NewTopLevelFunction(FunctionInfo* info)
    {
        // A function that reads an upvalue always has its upvalue cell. See MakeClosure.
        if (info->CaptureCount != 0)
        {
            throw new KernelUnsupportedException("LoadFunction of a function with captures is outside the kernel subset.");
        }

        return NewFunction(info, Value.Undefined);
    }

    /// <summary>
    /// Makes a function with the boxes its template captures from the running
    /// frame. <paramref name="scratch"/> is a free operand slot of the frame;
    /// it roots the box list while the function is allocated.
    /// </summary>
    private Value MakeClosure(Frame* frame, FunctionInfo* info, Value* scratch)
    {
        var captures = _templates[info->TemplateIndex].Captures;
        if (captures.Length == 0)
        {
            return Value.FromCell(NewFunction(info, Value.Undefined));
        }

        var values = AllocateValues(captures.Length, Value.Undefined);
        var items = (Value*)(values + Cell.ValuesItems);
        var localCount = frame->Code->LocalCount;
        var outerCaptures = frame->Function != null
            ? (*(FunctionInfo**)(frame->Function + Cell.FunctionInfo))->CaptureCount
            : 0;
        for (var i = 0; i < captures.Length; i++)
        {
            // The template names a local or an upvalue of this frame. Neither index was verified.
            var capture = captures[i];
            if ((uint)capture.Index >= (uint)(capture.IsLocalCapture ? localCount : outerCaptures))
            {
                throw new KernelUnsupportedException("A function captures a variable that its outer frame does not have.");
            }

            var box = capture.IsLocalCapture ? frame->Locals[capture.Index] : frame->Upvalues[capture.Index];
            if (!Cell.Is(box, CellKind.Box))
            {
                throw new KernelUnsupportedException("A function captures a variable that has no box.");
            }

            items[i] = box;
        }

        *scratch = Value.FromCell(values);
        _sp = scratch + 1;
        var function = NewFunction(info, *scratch);
        _sp = scratch;
        return Value.FromCell(function);
    }

    /// <summary>The object that <c>new</c> gives to an ordinary function as
    /// <c>this</c>. Undefined for a native, which makes its own result. The
    /// caller roots <paramref name="callee"/>.</summary>
    private Value ConstructReceiver(Value callee)
    {
        if (!Cell.Is(callee, CellKind.Function))
        {
            return Value.Undefined;
        }

        var function = callee.AsCell;
        var info = *(FunctionInfo**)(function + Cell.FunctionInfo);
        if ((info->Flags & FunctionFlags.Method) != 0)
        {
            throw TypeError("The callee is not a constructor");
        }

        Value prototype;
        if (Cell.ShapeId(function) == _prototypeShapeId)
        {
            var offset = _prototypeOffset;
            prototype = offset >= 0
                ? *(Value*)(function + offset)
                : ((Value*)(Cell.Field(function, Cell.AuxOffset).AsCell + Cell.ValuesItems))[~offset];
        }
        else
        {
            prototype = GetProperty(callee, AtomTable.Prototype);
            var functionShape = ShapeOf(function);
            if (functionShape.TryLookup(AtomTable.Prototype, out var slot, out var flags) && (flags & Shape.Accessor) == 0)
            {
                _prototypeShapeId = functionShape.Id;
                _prototypeOffset = CacheOffset(functionShape, slot);
            }
        }

        // The cached shape is for this prototype value, and no prototype was freed since.
        Shape shape;
        if (*(uint*)(function + Cell.FunctionConstructEpoch) == _epoch
            && *(ulong*)(function + Cell.FunctionConstructProto) == prototype.Bits)
        {
            shape = _shapes[*(uint*)(function + Cell.FunctionConstructShape)];
        }
        else
        {
            var target = Cell.IsObject(prototype) ? prototype : _intrinsics[Intrinsic.ObjectPrototype];
            shape = RootShape(target, CellKind.Object, ObjectInlineCapacity);
            *(ulong*)(function + Cell.FunctionConstructProto) = prototype.Bits;
            *(uint*)(function + Cell.FunctionConstructShape) = shape.Id;
            *(uint*)(function + Cell.FunctionConstructEpoch) = _epoch;
        }

        return Value.FromCell(AllocateObject(shape));
    }

    /// <summary>Builds a class with a constructor, methods and accessors. The
    /// frame's operand stack ends at its stored stack top.</summary>
    private Value BuildClass(Frame* frame, ClassTemplate template)
    {
        if (template.HasExtends || template.Fields.Count > 0 || template.StaticBlocks.Count > 0
            || template.Decorators is not null || template.PreMintsPrivateNames || template.NameKeySlot >= 0
            || template.BindNameToGlobal)
        {
            throw new KernelUnsupportedException($"Class '{template.Name}' uses a feature outside the kernel subset.");
        }

        var scratch = _sp;
        var mark = _handleTop;
        var constructor = Protect(MakeClosure(frame, FunctionInfoFor(template.ConstructorTemplate), scratch));
        var prototype = Protect(Value.FromCell(AllocateObject(_literalShape)));
        DefineOwn((*prototype).AsCell, AtomTable.Constructor, *constructor, Shape.Writable | Shape.Configurable);
        DefineOwn((*constructor).AsCell, AtomTable.Prototype, *prototype, 0);

        // The class name is bound inside the class body before any member can run.
        if (template.SelfNameSlot >= 0)
        {
            if (template.SelfNameSlot >= frame->Code->LocalCount
                || !Cell.Is(frame->Locals[template.SelfNameSlot], CellKind.Box))
            {
                throw new KernelUnsupportedException($"Class '{template.Name}' binds its name to a variable that has no box.");
            }

            Cell.Field(frame->Locals[template.SelfNameSlot].AsCell, Cell.BoxValue) = *constructor;
        }

        var member = Protect(Value.Undefined);
        var accessor = Protect(Value.Undefined);
        foreach (var method in template.Methods)
        {
            if (method.IsComputed || method.MangledPrivateKey is not null || method.StaticKey is null)
            {
                throw new KernelUnsupportedException($"Class '{template.Name}' has a computed or private member.");
            }

            var home = (method.IsStatic ? *constructor : *prototype).AsCell;
            var atom = Atoms.Intern(method.StaticKey);
            *member = MakeClosure(frame, FunctionInfoFor(method.Template), scratch);
            if (method.Kind == ClassMethodKind.Method)
            {
                DefineOwn(home, atom, *member, Shape.Writable | Shape.Configurable);
                continue;
            }

            DefineAccessor(home, atom, method.Kind == ClassMethodKind.Get ? *member : Value.Undefined,
                method.Kind == ClassMethodKind.Set ? *member : Value.Undefined, accessor);
        }

        var result = *constructor;
        _handleTop = mark;
        return result;
    }

    /// <summary>
    /// Defines or completes an accessor property. The caller roots the object,
    /// the getter and the setter. <paramref name="scratch"/> is a rooted slot
    /// that holds the accessor cell while the property is added.
    /// </summary>
    private void DefineAccessor(byte* obj, int atom, Value getter, Value setter, Value* scratch)
    {
        var shape = ShapeOf(obj);
        if (shape.TryLookup(atom, out var slot, out var flags))
        {
            if ((flags & Shape.Accessor) == 0)
            {
                throw new KernelUnsupportedException("Redefining a data property as an accessor is outside the kernel subset.");
            }

            var existing = (*SlotAddress(obj, shape, slot)).AsCell;
            if (!getter.IsUndefined)
            {
                Cell.Field(existing, Cell.AccessorGetter) = getter;
            }

            if (!setter.IsUndefined)
            {
                Cell.Field(existing, Cell.AccessorSetter) = setter;
            }

            // A cached getter is read through the accessor cell, so it sees the new function.
            return;
        }

        var accessor = AllocateCell(Cell.AccessorSize, CellKind.Accessor);
        Cell.Field(accessor, Cell.AccessorGetter) = getter;
        Cell.Field(accessor, Cell.AccessorSetter) = setter;
        *scratch = Value.FromCell(accessor);
        AddProperty(obj, shape, atom, Shape.Accessor | Shape.Configurable, *scratch);
        *scratch = Value.Undefined;
    }
}
