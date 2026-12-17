// Copyright © 2024 Martin Stoeckli.
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Android.AccessibilityServices;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Media;
using Android.Provider;
using Android.OS;
using Android.Runtime;
using Android.Views;
using Android.Views.Accessibility;
using Android.Views.InputMethods;
using Android.Widget;
using Microsoft.Extensions.DependencyInjection;
using SilentNotes.Models;
using SilentNotes.Platforms.Services;
using SilentNotes.Services;
using SilentNotes.ViewModels;
using SilentNotes.Workers;
using RouteNames = SilentNotes.RouteNames;
using Color = Android.Graphics.Color;
using Orientation = Android.Widget.Orientation;
using Uri = Android.Net.Uri;


namespace SilentNotes.Platforms
{
    public partial class FloatingButtonAccessibilityService
    {
        /// <summary>
        /// Gets a value indicating whether the clipboard is currently being captured.
        /// </summary>
        internal bool IsClipboardCaptureActive
        {
            get { return _clipboardListener != null; }
        }

        /// <summary>
        /// Enables or disables the capture of the browser url. Called when the user changes the
        /// setting while the service is already connected.
        /// </summary>
        internal void SetCaptureEnabled(bool enabled)
        {
            _captureEnabled = enabled;
            BrowserUrlTracker.CaptureEnabled = enabled;
        }


        private void RememberTextSelection(AccessibilityEvent e)
        {
            try
            {
                if (e.EventType != EventTypes.ViewTextSelectionChanged)
                    return;

                string text = null;
                if ((e.Text != null) && (e.Text.Count > 0))
                    text = e.Text[0]?.ToString();
                if (string.IsNullOrEmpty(text) && (e.Source != null))
                    text = e.Source.Text?.ToString();

                int from = e.FromIndex;
                int to = e.ToIndex;
                if (string.IsNullOrEmpty(text) || (from < 0) || (to > text.Length) || (to <= from))
                    return;

                _lastSelectionText = text.Substring(from, to - from);
                _lastSelectionTime = DateTime.UtcNow;
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not remember the text selection: " + ex);
            }
        }

        private string GetRecentSelection()
        {
            if (string.IsNullOrEmpty(_lastSelectionText))
                return null;
            if ((DateTime.UtcNow - _lastSelectionTime).TotalSeconds > SelectionMaxAgeSeconds)
                return null;
            return _lastSelectionText;
        }


        private void RefreshClipboardSettings()
        {
            if (ShouldMonitorClipboard())
                StartClipboardCapture();
            else
                StopClipboardCapture();
        }

        internal void SetClipboardMonitoringEnabled(bool enabled)
        {
            if (enabled)
                StartClipboardCapture();
            else
                StopClipboardCapture();
        }

        private void StartClipboardCapture()
        {
            if (_clipboardListener != null)
                return;

            try
            {
                _clipboardManager = GetSystemService(Context.ClipboardService) as ClipboardManager;
                if (_clipboardManager == null)
                    return;

                _clipboardCapture = new ClipboardCapture(this, GetServiceProvider());
                _clipboardListener = new ClipboardChangedListener(() => _clipboardCapture?.CaptureCurrentClip());
                _clipboardManager.AddPrimaryClipChangedListener(_clipboardListener);
                _clipboardCapture.CaptureCurrentClip();
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not start the clipboard capture: " + ex);
                _clipboardListener = null;
            }
        }

        private void StopClipboardCapture()
        {
            try
            {
                if ((_clipboardManager != null) && (_clipboardListener != null))
                    _clipboardManager.RemovePrimaryClipChangedListener(_clipboardListener);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not stop the clipboard capture: " + ex);
            }
            _clipboardListener = null;
        }

        internal void CaptureSelectedText()
        {
            string text = ReadSelectedText();
            if (string.IsNullOrWhiteSpace(text))
                text = GetRecentSelection();

            ILanguageService language = GetServiceProvider()?.GetService<ILanguageService>();

            if (string.IsNullOrWhiteSpace(text))
            {
                AnoteToast.Show(this, language?["clipboard_gesture_none"] ?? "No text selected", FeedbackSeverity.Warning);
                return;
            }

            try
            {
                _clipboardCapture = _clipboardCapture ?? new ClipboardCapture(this, GetServiceProvider());
                _clipboardCapture.StoreText(text);
                AnoteToast.Show(
                    this,
                    language?["clipboard_gesture_saved"] ?? "Pasted from your clipboard",
                    FeedbackSeverity.Unknown);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not capture the selected text: " + ex);
            }
        }

        private string ReadSelectedText()
        {
            try
            {
                AccessibilityNodeInfo root = RootInActiveWindow;
                if (root == null)
                    return null;

                AccessibilityNodeInfo node = FindNodeWithSelection(root, 0);
                if (node == null)
                    return null;

                string text = node.Text?.ToString();
                int start = node.TextSelectionStart;
                int end = node.TextSelectionEnd;
                if (string.IsNullOrEmpty(text) || (start < 0) || (end > text.Length) || (end <= start))
                    return null;

                return text.Substring(start, end - start);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not read the selected text: " + ex);
                return null;
            }
        }

        private static AccessibilityNodeInfo FindNodeWithSelection(AccessibilityNodeInfo node, int depth)
        {
            if ((node == null) || (depth > 30))
                return null;

            int start = node.TextSelectionStart;
            int end = node.TextSelectionEnd;
            if ((start >= 0) && (end > start) && (node.Text != null))
                return node;

            for (int index = 0; index < node.ChildCount; index++)
            {
                AccessibilityNodeInfo found = FindNodeWithSelection(node.GetChild(index), depth + 1);
                if (found != null)
                    return found;
            }
            return null;
        }

        private class ClipboardChangedListener : Java.Lang.Object, ClipboardManager.IOnPrimaryClipChangedListener
        {
            private readonly System.Action _callback;

            public ClipboardChangedListener(System.Action callback)
            {
                _callback = callback;
            }

            public void OnPrimaryClipChanged()
            {
                _callback();
            }
        }

        private void RefreshFromActiveWindow()
        {
            string packageName = RootInActiveWindow?.PackageName?.ToString();
            if (!string.IsNullOrEmpty(packageName) && BrowserPackages.Contains(packageName))
                RefreshFromPackage(packageName);
        }

        private void RefreshFromPackage(string packageName)
        {
            if (string.IsNullOrEmpty(packageName))
                return;

            var roots = new List<AccessibilityNodeInfo>();
            try
            {
                AccessibilityNodeInfo activeRoot = RootInActiveWindow;
                if (activeRoot != null)
                    roots.Add(activeRoot);

                IList<AccessibilityWindowInfo> windows = Windows;
                if (windows != null)
                {
                    foreach (AccessibilityWindowInfo window in windows)
                    {
                        AccessibilityNodeInfo windowRoot = null;
                        try
                        {
                            windowRoot = window?.Root;
                        }
                        catch (Exception)
                        {
                            windowRoot = null;
                        }
                        if (windowRoot != null)
                            roots.Add(windowRoot);
                    }
                }
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Error(LogTag, "Could not collect accessibility roots: " + ex);
                return;
            }

            foreach (AccessibilityNodeInfo root in roots)
            {
                try
                {
                    string url = FindUrl(root, packageName);
                    if (!string.IsNullOrEmpty(url))
                    {
                        BrowserUrlTracker.Update(url, packageName);
                        return;
                    }
                }
                catch (Exception ex)
                {
                    global::Android.Util.Log.Error(LogTag, "FindUrl failed: " + ex);
                    AnoteFileLog.Error("Accessibility", "FindUrl failed", ex);
                }
            }
        }

        private string FindUrl(AccessibilityNodeInfo root, string packageName)
        {
            if (root == null || string.IsNullOrEmpty(packageName))
                return null;

            foreach (string viewId in UrlViewIds)
            {
                IList<AccessibilityNodeInfo> nodes;
                try
                {
                    nodes = root.FindAccessibilityNodeInfosByViewId(packageName + ":id/" + viewId);
                }
                catch (Exception)
                {
                    continue;
                }
                if (nodes == null)
                    continue;
                foreach (AccessibilityNodeInfo node in nodes)
                {
                    if (node == null)
                        continue;
                    string url = ExtractUrl(node);
                    if (!string.IsNullOrEmpty(url))
                        return url;
                }
            }
            return WalkForUrl(root, 0);
        }

        private static string ExtractUrl(AccessibilityNodeInfo node)
        {
            if (node == null)
                return null;

            var candidates = new List<string>();
            try
            {
                if (node.Text != null)
                    candidates.Add(node.Text.ToString());
                if (node.ContentDescription != null)
                    candidates.Add(node.ContentDescription.ToString());
                if (global::Android.OS.Build.VERSION.SdkInt >= global::Android.OS.BuildVersionCodes.O)
                {
                    string hint = node.HintText?.ToString();
                    if (!string.IsNullOrEmpty(hint))
                        candidates.Add(hint);
                }
            }
            catch (Exception)
            {
                return null;
            }

            foreach (string candidate in candidates)
            {
                string normalized = NormalizeOmnibox(candidate);
                string url = BookyUrlUtils.FirstUrl(normalized);
                if (!string.IsNullOrEmpty(url))
                    return url;

                if (LooksLikeHostPath(normalized))
                    return "https://" + normalized;
            }
            return null;
        }

        private static string WalkForUrl(AccessibilityNodeInfo node, int depth)
        {
            if ((node == null) || (depth > 12))
                return null;

            string url = ExtractUrl(node);
            if (!string.IsNullOrEmpty(url))
                return url;

            int childCount;
            try
            {
                childCount = node.ChildCount;
            }
            catch (Exception)
            {
                return null;
            }

            for (int index = 0; index < childCount; index++)
            {
                AccessibilityNodeInfo child;
                try
                {
                    child = node.GetChild(index);
                }
                catch (Exception)
                {
                    continue;
                }
                if (child == null)
                    continue;
                string childUrl = WalkForUrl(child, depth + 1);
                if (!string.IsNullOrEmpty(childUrl))
                    return childUrl;
            }
            return null;
        }

        private static string NormalizeOmnibox(string raw)
        {
            string result = (raw ?? string.Empty).Trim();
            if (result.StartsWith("Secure", StringComparison.Ordinal))
                result = result.Substring("Secure".Length).Trim();
            if (result.StartsWith("www.", StringComparison.OrdinalIgnoreCase) && !result.Contains("://"))
                result = "https://" + result;
            return result;
        }

        private static bool LooksLikeHostPath(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Contains(' ') || value.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                return false;
            if (!value.Contains('.'))
                return false;

            try
            {
                System.Uri uri = new System.Uri("https://" + value);
                return !string.IsNullOrEmpty(uri.Host);
            }
            catch (Exception)
            {
                return false;
            }
        }

    }
}
