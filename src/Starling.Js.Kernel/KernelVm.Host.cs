// SPDX-License-Identifier: Apache-2.0
namespace Starling.Js.Kernel;

/// <summary>A JS value that a <see cref="HostObject"/> stores. Empty until set.</summary>
public struct Member
{
    // All bits clear when empty. No JS value has that encoding.
    internal Value Value;

    public readonly bool IsEmpty => Value.Bits == 0;
}

internal enum MemberVisit
{
    Mark,
    Verify,
    Clear,
}

/// <summary>What the collector hands to <see cref="HostObject.VisitMembers"/>.</summary>
public readonly unsafe ref struct MemberVisitor
{
    private readonly KernelVm _vm;
    private readonly MemberVisit _mode;

    internal MemberVisitor(KernelVm vm, MemberVisit mode)
    {
        _vm = vm;
        _mode = mode;
    }

    /// <summary>Reports a stored JS value.</summary>
    public void Visit(ref Member member)
    {
        if (_mode == MemberVisit.Clear)
        {
            member = default;
        }
        else if (!member.IsEmpty)
        {
            _vm.VisitFromPeer(member.Value, _mode);
        }
    }

    /// <summary>Reports a host object that this one refers to. Its JS object
    /// then lives as long as this one's.</summary>
    public void Visit(HostObject? other)
    {
        if (_mode != MemberVisit.Clear && other is not null && other.Owner == _vm && other.CellAddress != null)
        {
            _vm.VisitFromPeer(Value.FromCell(other.CellAddress), _mode);
        }
    }
}

/// <summary>
/// A C# object that JS code reaches through one JS object, its cell. The cell
/// owns the host object: the VM keeps the host object alive while the cell
/// lives. A reference from C# code to the host object does not keep the cell
/// alive. When the collector frees the cell it empties every
/// <see cref="Member"/>, so C# code that keeps JS state on a host object must
/// keep the cell reachable: from a <see cref="Root"/>, or from another host
/// object that reports it in <see cref="VisitMembers"/>.
/// </summary>
public abstract unsafe class HostObject
{
    internal KernelVm? Owner;
    internal byte* CellAddress;

    /// <summary>True while a JS object stands for this host object.</summary>
    public bool HasCell => CellAddress != null;

    /// <summary>
    /// Reports every <see cref="Member"/> field of this object, and every host
    /// object it refers to, to the visitor. The collector calls this during a
    /// collection, where the VM rejects any other use. A member or host object
    /// left out loses its JS state at the next collection.
    /// </summary>
    protected abstract void VisitMembers(ref MemberVisitor visitor);

    internal void Visit(ref MemberVisitor visitor) => VisitMembers(ref visitor);

    /// <summary>Stores a JS value in a member of this object.</summary>
    /// <exception cref="InvalidOperationException">This object has no cell.
    /// Without one the collector does not visit the member.</exception>
    protected void SetMember(ref Member member, Local value)
    {
        if (CellAddress == null)
        {
            throw new InvalidOperationException("A host object stores JS values only while it has a cell.");
        }

        member.Value = value.Value;
    }

    /// <summary>Reads a member of this object. Undefined when it is empty.</summary>
    protected static Local GetMember(HandleScope scope, ref Member member) =>
        scope.FromValue(member.IsEmpty ? Value.Undefined : member.Value);
}

/// <summary>The receiver, arguments and result of one call of a host function.</summary>
public readonly unsafe ref struct CallContext
{
    // The receiver is at [-1] and the result slot at [argc]. All are on the
    // VM stack, where the collector sees them for the whole call.
    private readonly Value* _args;

    internal CallContext(KernelVm vm, Value* args, int argc)
    {
        Vm = vm;
        _args = args;
        ArgumentCount = argc;
    }

    public KernelVm Vm { get; }

    public int ArgumentCount { get; }

    public Local This => new(_args - 1);

    /// <summary>The argument at the index. Undefined when the caller passed fewer.</summary>
    public Local Argument(int index) =>
        (uint)index < (uint)ArgumentCount ? new Local(_args + index) : new Local(Vm.UndefinedSlot);

    /// <summary>The host object that the receiver stands for.</summary>
    /// <remarks>Throws a JS TypeError when the receiver is not the cell of a
    /// <typeparamref name="T"/>. A script can call a host function on any value.</remarks>
    public T Receiver<T>()
        where T : HostObject
    {
        var receiver = _args[-1];
        if (Cell.Is(receiver, CellKind.HostObject) && Vm.PeerOf(receiver.AsCell) is T host)
        {
            return host;
        }

        throw Vm.TypeError("The receiver is not a host object of the expected type");
    }

    public void Return(double value) => _args[ArgumentCount] = Value.FromNumber(value);

    public void Return(Local value) => _args[ArgumentCount] = value.Value;
}

// Host objects: the table from a HostObject cell to its C# object, and what
// the collector does with it.
public sealed unsafe partial class KernelVm
{
    private const byte HostInlineCapacity = 1;
    private const int NoPeer = -1;

    private readonly Stack<int> _freePeers = new();
    private HostObject?[] _peers = new HostObject?[16];
    private int _peerCount;
    private HashSet<nint>? _verifyLive;

    internal HostObject? PeerOf(byte* cell)
    {
        var index = *(int*)(cell + Cell.HostPeer);
        return (uint)index < (uint)_peers.Length ? _peers[index] : null;
    }

    /// <summary>The cell of a host object, made at the first call. The caller
    /// roots <paramref name="prototype"/>.</summary>
    internal byte* WrapHost(HostObject host, Value prototype)
    {
        if (host.Owner is not null)
        {
            return host.Owner == this
                ? host.CellAddress
                : throw new InvalidOperationException("The host object has a cell in another VM.");
        }

        var target = Cell.IsObject(prototype) ? prototype : _intrinsics[Intrinsic.ObjectPrototype];
        var cell = AllocateObject(RootShape(target, CellKind.HostObject, HostInlineCapacity));
        *(long*)(cell + Cell.HostPeer) = NoPeer;

        int index;
        if (_freePeers.Count > 0)
        {
            index = _freePeers.Pop();
        }
        else
        {
            if (_peerCount == _peers.Length)
            {
                Array.Resize(ref _peers, _peers.Length * 2);
            }

            index = _peerCount++;
        }

        _peers[index] = host;
        *(int*)(cell + Cell.HostPeer) = index;
        host.Owner = this;
        host.CellAddress = cell;
        return cell;
    }

    private void VisitPeer(int index, MemberVisit mode)
    {
        if ((uint)index < (uint)_peers.Length && _peers[index] is { } host)
        {
            var visitor = new MemberVisitor(this, mode);
            host.Visit(ref visitor);
        }
    }

    internal void VisitFromPeer(Value value, MemberVisit mode)
    {
        if (mode == MemberVisit.Verify)
        {
            VerifyTraced(value);
        }
        else if (value.IsCell)
        {
            Mark(value.AsCell);
        }
    }

    /// <summary>The collector freed the cell: the host object keeps no JS state.</summary>
    private void ReleasePeer(int index)
    {
        if ((uint)index >= (uint)_peers.Length || _peers[index] is not { } host)
        {
            return;
        }

        VisitPeer(index, MemberVisit.Clear);
        host.Owner = null;
        host.CellAddress = null;
        _peers[index] = null;
        _freePeers.Push(index);
    }

    private void ReleaseAllPeers()
    {
        for (var i = 0; i < _peerCount; i++)
        {
            ReleasePeer(i);
        }
    }
}
