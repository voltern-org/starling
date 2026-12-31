// SPDX-License-Identifier: Apache-2.0
using Starling.Js.Runtime;

namespace Starling.Bindings.Streams;

internal static partial class ReadableStreamOps
{
    /// <summary>ReadableStreamPipeTo. Both streams must be unlocked.</summary>
    public static JsPromise ReadableStreamPipeTo(ReadableStream source, WritableStream dest, bool preventClose, bool preventAbort,
        bool preventCancel, AbortSignalObject? signal) =>
        new PipeToState(source, dest, preventClose, preventAbort, preventCancel, signal).Start();

    /// <summary>The state of one pipe. Its structure follows the reference
    /// implementation of the standard, since the standard states the pipe
    /// loop in prose.</summary>
    private sealed class PipeToState
    {
        private readonly JsRealm _realm;
        private readonly ReadableStream _source;
        private readonly WritableStream _dest;
        private readonly bool _preventClose;
        private readonly bool _preventAbort;
        private readonly bool _preventCancel;
        private readonly AbortSignalObject? _signal;
        private readonly ReadableStreamDefaultReader _reader;
        private readonly WritableStreamDefaultWriter _writer;
        private readonly JsPromise _promise;
        private bool _shuttingDown;
        private JsPromise _currentWrite;
        private Bindings.AbortAlgorithm? _abortAlgorithm;

        public PipeToState(ReadableStream source, WritableStream dest, bool preventClose, bool preventAbort, bool preventCancel,
            AbortSignalObject? signal)
        {
            _realm = source.Realm;
            _source = source;
            _dest = dest;
            _preventClose = preventClose;
            _preventAbort = preventAbort;
            _preventCancel = preventCancel;
            _signal = signal;
            _reader = AcquireReadableStreamDefaultReader(source);
            _writer = WritableStreamOps.AcquireWritableStreamDefaultWriter(dest);
            _promise = StreamPromises.New(_realm);
            _currentWrite = StreamPromises.ResolvedWithUndefined(_realm);
        }

        public JsPromise Start()
        {
            _source.Disturbed = true;
            if (_signal is { } signal)
            {
                if (signal.Aborted)
                {
                    AbortAlgorithm(signal.Reason);
                    return _promise;
                }

                _abortAlgorithm = signal.Add(AbortAlgorithm);
            }

            // Errors must be propagated forward.
            IsOrBecomesErrored(_source.State == ReadableStreamState.Errored, () => _source.StoredError, _reader.ClosedPromise, storedError =>
            {
                if (!_preventAbort)
                {
                    ShutdownWithAction(() => WritableStreamOps.WritableStreamAbort(_dest, storedError), storedError);
                }
                else
                {
                    Shutdown(storedError);
                }
            });

            // Errors must be propagated backward.
            IsOrBecomesErrored(_dest.State == WritableStreamState.Errored, () => _dest.StoredError, _writer.ClosedPromise, storedError =>
            {
                if (!_preventCancel)
                {
                    ShutdownWithAction(() => ReadableStreamCancel(_source, storedError), storedError);
                }
                else
                {
                    Shutdown(storedError);
                }
            });

            // Closing must be propagated forward.
            if (_source.State == ReadableStreamState.Closed)
            {
                SourceClosed();
            }
            else
            {
                StreamPromises.UponFulfillment(_realm, _reader.ClosedPromise, _ => SourceClosed());
            }

            // Closing must be propagated backward.
            if (WritableStreamOps.WritableStreamCloseQueuedOrInFlight(_dest) || _dest.State == WritableStreamState.Closed)
            {
                var destClosed = _realm.NewTypeError("The destination writable stream closed before all data could be piped to it.");
                if (!_preventCancel)
                {
                    ShutdownWithAction(() => ReadableStreamCancel(_source, destClosed), destClosed);
                }
                else
                {
                    Shutdown(destClosed);
                }
            }

            StreamPromises.MarkAsHandled(PipeLoop());
            return _promise;
        }

        private void AbortAlgorithm(JsValue error)
        {
            var actions = new List<Func<JsPromise>>();
            if (!_preventAbort)
            {
                actions.Add(() => _dest.State == WritableStreamState.Writable
                    ? WritableStreamOps.WritableStreamAbort(_dest, error)
                    : StreamPromises.ResolvedWithUndefined(_realm));
            }

            if (!_preventCancel)
            {
                actions.Add(() => _source.State == ReadableStreamState.Readable
                    ? ReadableStreamCancel(_source, error)
                    : StreamPromises.ResolvedWithUndefined(_realm));
            }

            ShutdownWithAction(() =>
            {
                var promises = new List<JsPromise>(actions.Count);
                foreach (var action in actions)
                {
                    promises.Add(action());
                }

                return StreamPromises.WaitForAll(_realm, promises);
            }, error);
        }

        private void SourceClosed()
        {
            if (!_preventClose)
            {
                ShutdownWithAction(() => WritableStreamOps.WritableStreamDefaultWriterCloseWithErrorPropagation(_writer), null);
            }
            else
            {
                Shutdown(null);
            }
        }

        private JsPromise PipeLoop()
        {
            var loop = StreamPromises.New(_realm);
            void Next(bool done)
            {
                if (done)
                {
                    StreamPromises.Resolve(_realm, loop, JsValue.Undefined);
                }
                else
                {
                    StreamPromises.Upon(_realm, PipeStep(), value => Next(JsValue.ToBoolean(value)),
                        reason => StreamPromises.Reject(_realm, loop, reason));
                }
            }

            Next(false);
            return loop;
        }

        private JsPromise PipeStep()
        {
            if (_shuttingDown)
            {
                return StreamPromises.ResolvedWith(_realm, JsValue.True);
            }

            // Submit the read as soon as there is capacity. Waiting on an
            // already fulfilled ready promise can trigger an extra source pull.
            var ready = _writer.ReadyPromise;
            return ready.State == PromiseState.Fulfilled
                ? Read()
                : StreamPromises.Transform(_realm, ready, _ => JsValue.Object(Read()));
        }

        private JsPromise Read()
        {
            if (_shuttingDown)
            {
                return StreamPromises.ResolvedWith(_realm, JsValue.True);
            }

            var read = StreamPromises.New(_realm);
            ReadableStreamDefaultReaderRead(_reader, new ReadRequest(
                // A read request can be fulfilled inside controller.enqueue().
                // Do not reenter the sink from the source's call stack.
                chunk => _realm.Microtasks.Enqueue(() =>
                {
                    _currentWrite = StreamPromises.Transform(_realm,
                        WritableStreamOps.WritableStreamDefaultWriterWrite(_writer, chunk), null, static _ => JsValue.Undefined);
                    StreamPromises.Resolve(_realm, read, JsValue.False);
                }),
                () => StreamPromises.Resolve(_realm, read, JsValue.True),
                e => StreamPromises.Reject(_realm, read, e)));
            return read;
        }

        private void IsOrBecomesErrored(bool errored, Func<JsValue> storedError, JsPromise promise, Action<JsValue> action)
        {
            if (errored)
            {
                action(storedError());
            }
            else
            {
                StreamPromises.UponRejection(_realm, promise, action);
            }
        }

        private JsPromise WaitForWritesToFinish()
        {
            var oldCurrentWrite = _currentWrite;
            return StreamPromises.Transform(_realm, _currentWrite, _ =>
                ReferenceEquals(oldCurrentWrite, _currentWrite) ? JsValue.Undefined : JsValue.Object(WaitForWritesToFinish()));
        }

        /// <summary>Shut down with an action. A null error means the original
        /// completion was not an error.</summary>
        private void ShutdownWithAction(Func<JsPromise> action, JsValue? originalError)
        {
            if (_shuttingDown)
            {
                return;
            }

            _shuttingDown = true;
            void DoTheRest()
            {
                StreamPromises.Upon(_realm, StreamSupport.Catching(_realm, action),
                    _ => Finalize(originalError),
                    newError => Finalize(newError));
            }

            if (_dest.State == WritableStreamState.Writable && !WritableStreamOps.WritableStreamCloseQueuedOrInFlight(_dest))
            {
                StreamPromises.UponFulfillment(_realm, WaitForWritesToFinish(), _ => DoTheRest());
            }
            else
            {
                DoTheRest();
            }
        }

        private void Shutdown(JsValue? error)
        {
            if (_shuttingDown)
            {
                return;
            }

            _shuttingDown = true;
            if (_dest.State == WritableStreamState.Writable && !WritableStreamOps.WritableStreamCloseQueuedOrInFlight(_dest))
            {
                StreamPromises.UponFulfillment(_realm, WaitForWritesToFinish(), _ => Finalize(error));
            }
            else
            {
                Finalize(error);
            }
        }

        private void Finalize(JsValue? error)
        {
            _abortAlgorithm?.Remove();
            WritableStreamOps.WritableStreamDefaultWriterRelease(_writer);
            ReadableStreamDefaultReaderRelease(_reader);
            if (error is { } reason)
            {
                StreamPromises.Reject(_realm, _promise, reason);
            }
            else
            {
                StreamPromises.Resolve(_realm, _promise, JsValue.Undefined);
            }
        }
    }
}
