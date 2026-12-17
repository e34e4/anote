// Copyright © 2026 aNote.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;

namespace SilentNotes.Workers
{
    /// <summary>
    /// Coordinates Blazor component re-renders with mobile activity pause/resume lifecycle.
    /// While the Android WebView is paused (backgrounded or screen off), background timers,
    /// PropertyChanged events, and messenger notifications defer their render requests instead
    /// of queuing render batches over a suspended WebView IPC channel (the primary cause of
    /// BrowserRenderer / LogicalElement DOM desyncs on resume). When the activity resumes,
    /// deferred renders are coalesced to one pass per live component and flushed.
    /// </summary>
    public static class BlazorRenderGate
    {
        private static volatile bool _isPaused;
        private static readonly ConcurrentDictionary<object, Func<Task>> _pendingRenders =
            new ConcurrentDictionary<object, Func<Task>>();

        /// <summary>
        /// Gets a value indicating whether the host UI/WebView is currently paused.
        /// </summary>
        public static bool IsPaused => _isPaused;

        /// <summary>
        /// Marks the host UI/WebView as paused so background render requests are deferred and coalesced.
        /// </summary>
        public static void Pause()
        {
            _isPaused = true;
        }

        /// <summary>
        /// Marks the host UI/WebView as active and flushes any coalesced render requests that arrived
        /// while paused.
        /// </summary>
        public static void ResumeAndFlush()
        {
            _isPaused = false;

            foreach (var key in _pendingRenders.Keys)
            {
                if (_pendingRenders.TryRemove(key, out Func<Task> renderAction))
                {
                    _ = RunSafeAsync(renderAction);
                }
            }
        }

        /// <summary>
        /// Requests a Blazor render for <paramref name="owner"/>. If the host is paused, the latest
        /// callback is stored and coalesced until <see cref="ResumeAndFlush"/> is called. Otherwise,
        /// it runs immediately inside a safe wrapper that absorbs disposal/detachment races.
        /// </summary>
        public static void RequestRender(object owner, Func<Task> renderAction)
        {
            if (owner == null || renderAction == null)
                return;

            if (_isPaused)
            {
                _pendingRenders[owner] = renderAction;
                return;
            }

            _ = RunSafeAsync(renderAction);
        }

        /// <summary>
        /// Removes any pending deferred render for a disposed component so it will never be invoked
        /// on resume.
        /// </summary>
        public static void Unregister(object owner)
        {
            if (owner == null)
                return;

            _pendingRenders.TryRemove(owner, out _);
        }

        private static async Task RunSafeAsync(Func<Task> renderAction)
        {
            try
            {
                await renderAction().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // Component or renderer was disposed while the render was queued.
            }
            catch (InvalidOperationException)
            {
                // Component detached from renderer during navigation/teardown.
            }
            catch (Exception ex)
            {
                AnoteFileLog.Warn("BlazorRenderGate", "Deferred/background render failed", ex);
            }
        }
    }
}
