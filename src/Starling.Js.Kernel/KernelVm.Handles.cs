// SPDX-License-Identifier: Apache-2.0
using System.Runtime.InteropServices;
using Starling.Js.Bytecode;

namespace Starling.Js.Kernel;

/// <summary>
/// A JS value in C# code. It reads a slot that the collector treats as a
/// root, so the value stays alive while the handle's scope or call lasts.
/// </summary>
public readonly unsafe ref struct Local
{
    private readonly Value* _slot;

    internal Local(Value* slot) => _slot = slot;

    internal Value Value => *_slot;

    public bool IsUndefined => (*_slot).IsUndefined;

    public bool IsNumber => (*_slot).IsNumber;

    public bool IsObject => Cell.IsObject(*_slot);

    /// <summary>The number.</summary>
    /// <exception cref="InvalidOperationException">The value is not a number.</exception>
    public double AsNumber() =>
        (*_slot).IsNumber ? (*_slot).AsNumber : throw new InvalidOperationException("The value is not a number.");
}

/// <summary>
/// A C# function that JS code can call. A struct implements it, so the VM
/// calls the method through a plain function pointer and the host needs no
/// unsafe code.
/// </summary>
public interface IHostFunction
{
    /// <summary>Runs the function. A script can call it with any receiver and any arguments.</summary>
    static abstract void Invoke(ref CallContext context);
}

/// <summary>A JS value that stays alive until the root is disposed.</summary>
public sealed class Root : IDisposable
{
    internal Root(KernelVm vm, int index)
    {
        Vm = vm;
        Index = index;
    }

    internal KernelVm? Vm { get; private set; }

    internal int Index { get; }

    public void Dispose()
    {
        Vm?.FreeRoot(Index);
        Vm = null;
    }
}

/// <summary>
/// Makes handles for one C# method. The scope takes a reference to a local of
/// the method that opens it, so the compiler gives the scope and every handle
/// from it the lifetime of that method: a handle cannot be returned, stored in
/// a field or captured. Dispose the scope when the method ends; scopes nest.
/// </summary>
public readonly unsafe ref struct HandleScope
{
    private readonly ref byte _anchor;
    private readonly KernelVm _vm;
    private readonly Value* _mark;

    /// <summary>Opens a scope for the calling method.</summary>
    /// <param name="vm">The VM whose values the handles hold.</param>
    /// <param name="anchor">A local variable of the calling method.</param>
    public HandleScope(KernelVm vm, ref byte anchor)
    {
        ArgumentNullException.ThrowIfNull(vm);
        _anchor = ref anchor;
        _vm = vm;
        _mark = vm.OpenHandles();
    }

    public void Dispose()
    {
        // The anchor is the caller's local, so the scope still has its owner.
        _anchor = 0;
        _vm.CloseHandles(_mark);
    }

    public Local Undefined() => FromValue(Value.Undefined);

    public Local Number(double value) => FromValue(Value.FromNumber(value));

    public Local Global() => FromValue(_vm.GlobalValue);

    public Local NewObject() => FromValue(_vm.NewLiteralObject());

    /// <summary>Makes a JS function that calls <typeparamref name="TFunction"/>.</summary>
    public Local NewFunction<TFunction>()
        where TFunction : struct, IHostFunction =>
        FromValue(_vm.NewHostFunction(&Invoke<TFunction>));

    private static void Invoke<TFunction>(ref CallContext context)
        where TFunction : struct, IHostFunction =>
        TFunction.Invoke(ref context);

    /// <summary>The JS object that stands for a host object. The first call
    /// makes it, with the prototype given. See <see cref="HostObject"/> for
    /// how long it lives.</summary>
    public Local Wrap(HostObject host, Local prototype)
    {
        ArgumentNullException.ThrowIfNull(host);
        return FromValue(Value.FromCell(_vm.WrapHost(host, prototype.Value)));
    }

    public Root CreateRoot(Local value) => _vm.NewRoot(value.Value);

    public Local Get(Root root)
    {
        ArgumentNullException.ThrowIfNull(root);
        return FromValue(_vm.ReadRoot(root));
    }

    public Local GetProperty(Local target, string name) =>
        FromValue(_vm.GetProperty(target.Value, _vm.Atoms.Intern(name)));

    public void SetProperty(Local target, string name, Local value) =>
        _vm.SetPropertySlow(target.Value, _vm.Atoms.Intern(name), value.Value, _vm.Uncached, strict: true);

    /// <summary>Defines an accessor property with this getter and no setter.</summary>
    public void DefineGetter(Local target, string name, Local getter) =>
        _vm.DefineGetter(target.Value, _vm.Atoms.Intern(name), getter.Value);

    public Local Call(Local function, Local thisValue) =>
        FromValue(_vm.CallFromHost(function.Value, thisValue.Value, null, 0));

    public Local Call(Local function, Local thisValue, Local argument)
    {
        var value = argument.Value;
        return FromValue(_vm.CallFromHost(function.Value, thisValue.Value, &value, 1));
    }

    internal Local FromValue(Value value) => new(_vm.Protect(value));
}

// What C# code outside the kernel uses: programs, handles and roots.
public sealed unsafe partial class KernelVm
{
    private Value* _roots;
    private int _rootCount;
    private int _rootCapacity;
    private readonly Stack<int> _freeRoots = new();

    internal Value* UndefinedSlot => _intrinsics + Intrinsic.Undefined;

    internal InlineCache* Uncached => _uncached;

    internal Value GlobalValue => _intrinsics[Intrinsic.Global];

    /// <summary>Runs a program and returns its result.</summary>
    /// <exception cref="KernelJsException">The program threw a value that it did not catch.</exception>
    /// <exception cref="KernelUnsupportedException">The program uses a feature
    /// outside the kernel subset, or its result is not a number.</exception>
    public double RunNumber(Chunk chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var block = CodeBlockFor(chunk);

        // A program has no function cell, so it has no upvalues to read.
        if (block->MaxUpvalue >= 0)
        {
            throw new KernelUnsupportedException("A program that reads an upvalue is outside the kernel subset.");
        }

        // Under a running JS frame a thrown value goes on to that frame.
        var outermost = _frame == _frames;
        Value result;
        try
        {
            result = Enter(block, null, GlobalValue, null, 0, FrameFlags.None);
        }
        catch (JsThrowSignal) when (outermost)
        {
            throw Uncaught();
        }

        return result.IsNumber
            ? result.AsNumber
            : throw new KernelUnsupportedException("The result of the program is not a number.");
    }

    /// <summary>Calls a function for C# code. Under a running JS frame a
    /// thrown value goes on to that frame. Otherwise C# code gets it.</summary>
    internal Value CallFromHost(Value callee, Value thisValue, Value* args, int argc)
    {
        var outermost = _frame == _frames;
        try
        {
            return CallFunction(callee, thisValue, args, argc);
        }
        catch (JsThrowSignal) when (outermost)
        {
            throw Uncaught();
        }
    }

    private KernelJsException Uncaught()
    {
        var thrown = _pendingException;
        _pendingException = Value.Undefined;
        return new KernelJsException(DescribeThrown(thrown));
    }

    /// <summary>Puts a value in a new handle slot, where the collector sees it.</summary>
    internal Value* Protect(Value value)
    {
        if (_handleTop == _handleLimit)
        {
            throw new InvalidOperationException("Too many open handles.");
        }

        *_handleTop = value;
        return _handleTop++;
    }

    internal Value* OpenHandles()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfCollecting();
        return _handleTop;
    }

    internal void CloseHandles(Value* mark)
    {
        // An outer scope that closes first has already dropped these handles.
        if (!_disposed && mark < _handleTop)
        {
            _handleTop = mark;
        }
    }

    internal Value NewLiteralObject() => Value.FromCell(AllocateObject(_literalShape));

    internal Value NewHostFunction(delegate* managed<ref CallContext, void> function)
    {
        var native = AllocateObject(_nativeShape);
        *(nint*)(native + Cell.NativeEntry) = (nint)function;
        *(long*)(native + Cell.NativeBehavior) = (long)NativeBehavior.Host;
        return Value.FromCell(native);
    }

    /// <summary>The caller roots the object and the getter.</summary>
    internal void DefineGetter(Value target, int atom, Value getter)
    {
        if (!Cell.IsObject(target))
        {
            throw new InvalidOperationException("An accessor needs an object.");
        }

        var mark = _handleTop;
        DefineAccessor(target.AsCell, atom, getter, Value.Undefined, Protect(Value.Undefined));
        _handleTop = mark;
    }

    internal Root NewRoot(Value value)
    {
        int index;
        if (_freeRoots.Count > 0)
        {
            index = _freeRoots.Pop();
        }
        else
        {
            if (_rootCount == _rootCapacity)
            {
                _rootCapacity = Math.Max(16, _rootCapacity * 2);
                _roots = (Value*)NativeMemory.Realloc(_roots, (nuint)_rootCapacity * (nuint)sizeof(Value));
            }

            index = _rootCount++;
        }

        _roots[index] = value;
        return new Root(this, index);
    }

    internal Value ReadRoot(Root root)
    {
        if (root.Vm != this)
        {
            throw new InvalidOperationException("The root is disposed or belongs to another VM.");
        }

        // A root of this VM that is not disposed has an index below the count.
        return _roots[root.Index];
    }

    internal void FreeRoot(int index)
    {
        if (!_disposed)
        {
            _roots[index] = Value.Undefined;
            _freeRoots.Push(index);
        }
    }

    private void ThrowIfCollecting()
    {
        if (_collecting)
        {
            throw new InvalidOperationException("The VM is collecting. A host object used it from VisitMembers.");
        }
    }
}
