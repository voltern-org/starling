using WindowTimers = Starling.Js.Hosting.WindowTimers;
using Starling.Js.Bytecode;
using Starling.Js.Parse;
using Starling.Js.Runtime;
using Starling.Loop;

namespace Starling.Bindings;

/// <summary>
/// HTML "Timers": installs <c>setTimeout</c>, <c>setInterval</c>,
/// <c>clearTimeout</c>, <c>clearInterval</c> and <c>queueMicrotask</c> as
/// global functions backed by a <see cref="WebEventLoop"/>.
/// </summary>
/// <remarks>
/// A function handler is called with the global as <c>this</c> and the extra
/// arguments. Any other handler is converted to a string when the timer is set
/// and runs as a classic script when it fires. Starling has no Content
/// Security Policy, so string handlers are never blocked. A handler that
/// throws is reported as an <c>error</c> event at the global; other timers
/// keep running.
/// </remarks>
public static class TimersBinding
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<JsRealm, WindowTimers> RealmTimers = [];

    /// <summary>Run <paramref name="task"/> from the realm's timer list after <paramref name="delayMs"/>, on the
    /// same clock as <c>setTimeout</c>. Returns false when no event loop drives the realm.</summary>
    internal static bool TrySetTimeout(JsRealm realm, Action task, int delayMs)
    {
        if (!RealmTimers.TryGetValue(realm, out var timers))
        {
            return false;
        }

        timers.SetTimeout(task, delayMs);
        return true;
    }

    /// <summary>Defines <c>setTimeout</c>, <c>setInterval</c>, their clear
    /// functions and <c>queueMicrotask</c> on the global of <paramref name="runtime"/>.</summary>
    /// <param name="runtime">The runtime whose global gets the timer functions.</param>
    /// <param name="loop">The event loop that runs timer tasks.</param>
    /// <param name="globalName">The global's interface name, such as <c>Window</c>,
    /// which names the Trusted Types sinks of string handlers.</param>
    public static void Install(JsRuntime runtime, WebEventLoop loop, string globalName)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(loop);

        var realm = runtime.Realm;
        var timers = new WindowTimers(loop);
        RealmTimers.AddOrUpdate(realm, timers);

        // HTML timer initialization steps: the timer task aborts while scripting is
        // disabled for the window, whatever the handler. A window's document is fixed.
        var scriptingDisabled = WindowBinding.IsScriptingDisabled(realm);

        var setTimeout = new JsNativeFunction(realm, "setTimeout", 1, (_, args) =>
        {
            var (task, timeout) = ParseTimerArgs(runtime, args, scriptingDisabled, globalName + " setTimeout");
            return JsValue.Number(timers.SetTimeout(task, timeout));
        }, isConstructor: false);

        var setInterval = new JsNativeFunction(realm, "setInterval", 1, (_, args) =>
        {
            var (task, timeout) = ParseTimerArgs(runtime, args, scriptingDisabled, globalName + " setInterval");
            return JsValue.Number(timers.SetInterval(task, timeout));
        }, isConstructor: false);

        // clearTimeout and clearInterval share the one map of active timers.
        JsValue Clear(JsValue _, JsValue[] args)
        {
            var id = args.Length > 0 ? AbstractOperations.ToInt32(realm, args[0]) : 0;
            timers.Clear(id);
            return JsValue.Undefined;
        }

        // HTML "queueMicrotask": a throwing callback is reported, and the
        // checkpoint goes on with the next microtask.
        var queueMicrotask = new JsNativeFunction(realm, "queueMicrotask", 1, (_, args) =>
        {
            var cb = args.Length > 0 ? args[0] : JsValue.Undefined;
            if (!AbstractOperations.IsCallable(cb))
            {
                throw new JsThrow(realm.NewTypeError("queueMicrotask callback is not callable"));
            }

            realm.Microtasks.Enqueue(() => InvokeFunction(runtime, cb, JsValue.Undefined, [], "Uncaught"));
            return JsValue.Undefined;
        }, isConstructor: false);

        DefineGlobal(realm, "setTimeout", setTimeout);
        DefineGlobal(realm, "setInterval", setInterval);
        DefineGlobal(realm, "clearTimeout", new JsNativeFunction(realm, "clearTimeout", 0, Clear, isConstructor: false));
        DefineGlobal(realm, "clearInterval", new JsNativeFunction(realm, "clearInterval", 0, Clear, isConstructor: false));
        DefineGlobal(realm, "queueMicrotask", queueMicrotask);

        // Performance observer tasks run on this loop, so a pending delivery
        // keeps the page pump alive like any other task.
        PerformanceBinding.UseTaskQueue(realm, task => loop.SetTimeout(task, 0));

        // AbortSignal.timeout runs on this loop's timer task source, not the
        // page's replaceable setTimeout, and checkpoints after its steps.
        AbortBinding.UseTimers(realm, (steps, delay) =>
        {
            Action? pending = steps;
            var id = loop.SetTimeout(() =>
            {
                if (pending is { } task)
                {
                    runtime.WithActiveVm(task);
                }
            }, delay);
            return () =>
            {
                // The loop can retain a cleared timer behind an earlier deadline.
                pending = null;
                loop.ClearTimeout(id);
            };
        });
        XhrBinding.UseLoop(realm, loop);
    }

    private static void DefineGlobal(JsRealm realm, string name, JsNativeFunction fn)
    {
        realm.GlobalObject.DefineOwnProperty(name,
            EventTargetBinding.IdlOperationProperty(JsValue.Object(fn)));
    }

    // Web IDL conversions for (TimerHandler handler, optional long timeout = 0, any... arguments).
    private static (Action Task, int Timeout) ParseTimerArgs(JsRuntime runtime, JsValue[] args, bool scriptingDisabled, string sink)
    {
        var realm = runtime.Realm;
        var handler = args.Length > 0 ? args[0] : JsValue.Undefined;
        Action task;
        if (AbstractOperations.IsCallable(handler))
        {
            var forwarded = args.Length > 2 ? args[2..] : [];
            var global = JsValue.Object(realm.GlobalObject);
            task = () => InvokeFunction(runtime, handler, global, forwarded, TimerPrefix);
        }
        else
        {
            // HTML timer initialization steps: a string handler passes the
            // TrustedScript check when the timer starts, not when it runs.
            var source = TrustedTypeSinks.Script(realm, handler, sink);
            task = () => RunStringHandler(runtime, source);
        }

        var timeout = args.Length > 1 && !args[1].IsUndefined ? AbstractOperations.ToInt32(realm, args[1]) : 0;
        return (scriptingDisabled ? static () => { } : task, timeout);
    }

    private const string TimerPrefix = "Uncaught (in timer)";

    private static void InvokeFunction(JsRuntime runtime, JsValue handler, JsValue thisValue, JsValue[] args, string consolePrefix)
    {
        var realm = runtime.Realm;
        runtime.WithActiveVm(() =>
        {
            try
            {
                if (realm.ActiveVm is { } vm && handler.IsObject && handler.AsObject is JsFunction fn)
                {
                    vm.CallFunction(fn, thisValue, args);
                }
                else
                {
                    AbstractOperations.Call(realm.ActiveVm, handler, thisValue, args);
                }
            }
            catch (Exception ex) when (!ErrorReporting.IsHostCancellation(ex))
            {
                ErrorReporting.ReportCallbackException(realm, ex, consolePrefix);
            }
        });
    }

    // HTML timer initialization steps: a string handler becomes a classic
    // script, created and run when the timer fires.
    private static void RunStringHandler(JsRuntime runtime, string source)
    {
        var realm = runtime.Realm;
        runtime.WithActiveVm(() =>
        {
            try
            {
                realm.HostEnsureCanCompileStrings?.Invoke(new StringCompilationRequest(StringCompilationType.Timer, source, Trusted: false));
                var chunk = JsCompiler.Compile(new JsParser(source).ParseProgram(), "<timer>");
                new JsVm(runtime).Run(chunk);
            }
            catch (JsThrow ex)
            {
                ErrorReporting.Report(realm, ex.Value, ex, TimerPrefix);
            }
            catch (JsParseException ex)
            {
                ErrorReporting.Report(realm, realm.NewSyntaxError(ex.Message), null, TimerPrefix);
            }
        });
    }

    internal static bool TryCoerceId(JsValue[] args, out int id)
    {
        id = 0;
        if (args.Length == 0)
        {
            return false;
        }

        var n = JsValue.ToNumber(args[0]);
        if (double.IsNaN(n) || double.IsInfinity(n))
        {
            return false;
        }

        if (n < int.MinValue || n > int.MaxValue)
        {
            return false;
        }

        id = (int)n;
        return true;
    }
}
