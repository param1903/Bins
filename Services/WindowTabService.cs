using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using WinBins.Interop;
using WinBins.Models;

namespace WinBins.Services
{
    public sealed class SupportedTabbedApp
    {
        public string Key { get; }
        public string DisplayName { get; }
        public string ExeName { get; }

        public SupportedTabbedApp(string key, string displayName, string exeName)
        {
            Key = key;
            DisplayName = displayName;
            ExeName = exeName;
        }
    }

    public sealed class WindowTabEntry
    {
        public IntPtr WindowHwnd { get; set; }
        public string AppKey { get; set; }
        public string Title { get; set; }
        public bool IsSelected { get; set; }
        public bool IsPinned { get; set; }
        public int TabIndex { get; set; }
        public System.Windows.Media.ImageSource Icon { get; set; }
        public AutomationElement Element { get; set; }
        public AutomationElement CloseButtonElement { get; set; }
    }

    /// <summary>
    /// Asynchronously discovers, caches, activates, and closes open tabs for supported tabbed Windows 11 apps
    /// (File Explorer, Edge, Chrome, Brave, Firefox, Windows Terminal, Notepad) using UI Automation without
    /// ever blocking the WPF UI thread.
    /// </summary>
    public static class WindowTabService
    {
        public static readonly SupportedTabbedApp[] SupportedApps = new[]
        {
            new SupportedTabbedApp("explorer", "File Explorer", "explorer.exe"),
            new SupportedTabbedApp("msedge", "Edge", "msedge.exe"),
            new SupportedTabbedApp("chrome", "Chrome", "chrome.exe"),
            new SupportedTabbedApp("brave", "Brave", "brave.exe"),
            new SupportedTabbedApp("firefox", "Firefox", "firefox.exe"),
            new SupportedTabbedApp("windowsterminal", "Terminal", "WindowsTerminal.exe"),
            new SupportedTabbedApp("notepad", "Notepad", "Notepad.exe")
        };

        private sealed class CachedTabSnapshot
        {
            public List<WindowTabEntry> Tabs;
            public int CapturedTick;
        }

        private static readonly object CacheLock = new object();
        private static readonly Dictionary<IntPtr, CachedTabSnapshot> TabCache = new Dictionary<IntPtr, CachedTabSnapshot>();
        private static readonly Dictionary<IntPtr, int> LastWarmTick = new Dictionary<IntPtr, int>();

        /// <summary>
        /// Quietly caches open tabs on a background thread while a tabbed window is visible (not minimized),
        /// so its tabs remain immediately available in Peek even after the user minimizes the window.
        /// </summary>
        public static void WarmCacheForWindowIfNeeded(AppConfig config, IntPtr hwnd)
        {
            if (config == null || !config.ShowWindowTabsInPeek || hwnd == IntPtr.Zero)
                return;
            if (!Win32Interop.IsWindow(hwnd) || Win32Interop.IsIconic(hwnd))
                return;

            if (!IsTabPeekEnabledForWindow(config, hwnd, out string appKey))
                return;

            int now = Environment.TickCount;
            lock (CacheLock)
            {
                if (LastWarmTick.TryGetValue(hwnd, out int lastTick) && Math.Abs(now - lastTick) < 8000)
                    return;
                LastWarmTick[hwnd] = now;
            }

            Task.Run(() =>
            {
                try
                {
                    if (!Win32Interop.IsWindow(hwnd) || Win32Interop.IsIconic(hwnd))
                        return;
                    List<WindowTabEntry> live = ReadTabsViaUiAutomation(hwnd, appKey, CancellationToken.None);
                    if (live.Count > 0)
                    {
                        StoreCachedTabs(hwnd, live);
                    }
                }
                catch
                {
                }
            });
        }

        public static bool IsAppEnabled(AppConfig config, string appKey)
        {
            if (config == null || !config.ShowWindowTabsInPeek || string.IsNullOrWhiteSpace(appKey))
                return false;

            if (config.DisabledTabPeekApps == null || config.DisabledTabPeekApps.Count == 0)
                return true;

            return !config.DisabledTabPeekApps.Any(k => string.Equals(k, appKey, StringComparison.OrdinalIgnoreCase));
        }

        public static string IdentifyTabbedAppKey(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !Win32Interop.IsWindow(hwnd))
                return null;

            Win32Interop.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || !Win32Interop.TryGetProcessExecutablePath(pid, out string exePath))
                return null;

            string exeName = Path.GetFileName(exePath);
            if (string.IsNullOrWhiteSpace(exeName))
                return null;

            if (string.Equals(exeName, "explorer.exe", StringComparison.OrdinalIgnoreCase))
            {
                string cls = Win32Interop.GetWindowClassNameSafe(hwnd);
                return string.Equals(cls, "CabinetWClass", StringComparison.OrdinalIgnoreCase) ? "explorer" : null;
            }

            for (int i = 0; i < SupportedApps.Length; i++)
            {
                if (string.Equals(SupportedApps[i].ExeName, exeName, StringComparison.OrdinalIgnoreCase))
                    return SupportedApps[i].Key;
            }

            return null;
        }

        public static bool IsTabPeekEnabledForWindow(AppConfig config, IntPtr hwnd, out string appKey)
        {
            appKey = null;
            if (config == null || !config.ShowWindowTabsInPeek)
                return false;

            appKey = IdentifyTabbedAppKey(hwnd);
            return !string.IsNullOrWhiteSpace(appKey) && IsAppEnabled(config, appKey);
        }

        public static Task<List<WindowTabEntry>> GetWindowTabsAsync(IntPtr hwnd, string appKey, CancellationToken token)
        {
            return Task.Run(() =>
            {
                if (token.IsCancellationRequested || hwnd == IntPtr.Zero || !Win32Interop.IsWindow(hwnd))
                    return new List<WindowTabEntry>();

                // While a browser/app window is minimized, Chromium/Firefox often return empty UIA tab trees;
                // serve the last-known snapshot captured while the window was visible (no short expiry while minimized).
                bool isMin = Win32Interop.IsIconic(hwnd);
                if (isMin)
                {
                    List<WindowTabEntry> cached = TryGetCachedTabs(hwnd, maxAgeMs: int.MaxValue);
                    if (cached != null && cached.Count > 0)
                        return cached;
                }

                List<WindowTabEntry> live = ReadTabsViaUiAutomation(hwnd, appKey, token);
                if (live.Count > 0)
                {
                    StoreCachedTabs(hwnd, live);
                    return live;
                }

                // Fallback to recent cache if UIA was momentarily busy
                List<WindowTabEntry> fallback = TryGetCachedTabs(hwnd, maxAgeMs: 30000);
                return fallback ?? new List<WindowTabEntry>();
            }, token);
        }

        private static List<WindowTabEntry> ReadTabsViaUiAutomation(IntPtr hwnd, string appKey, CancellationToken token)
        {
            var results = new List<WindowTabEntry>();
            try
            {
                AutomationElement root = AutomationElement.FromHandle(hwnd);
                if (root == null || token.IsCancellationRequested)
                    return results;

                // Walk the native app chrome WITHOUT descending into ControlType.Document (web page DOM),
                // so in-page ARIA role="tablist" bars (like YouTube's "All / Related / For you" chips)
                // are never mistaken for browser tabs.
                var foundTabElements = new List<AutomationElement>();
                CollectChromeTabItems(root, foundTabElements, depth: 0, maxDepth: 10, token);

                if (foundTabElements.Count == 0)
                    return results;

                // Capture a single offscreen snapshot of the window (when not minimized) so we can crop
                // each tab's real 16x16 favicon directly from its UIA BoundingRectangle (zero extensions/network!).
                System.Drawing.Bitmap windowBmp = null;
                Win32Interop.RECT winRect = default;
                double dpiScale = 1.0;
                try
                {
                    if (!Win32Interop.IsIconic(hwnd) &&
                        Win32Interop.GetWindowRect(hwnd, out winRect))
                    {
                        uint dpi = Win32Interop.GetDpiForWindow(hwnd);
                        dpiScale = dpi > 0 ? dpi / 96.0 : 1.0;
                        windowBmp = CaptureWindowBitmapForTabIcons(hwnd, winRect);
                    }

                    int maxTabs = Math.Min(foundTabElements.Count, 30);
                    int idx = 0;
                    for (int i = 0; i < maxTabs; i++)
                    {
                        if (token.IsCancellationRequested)
                            break;

                        try
                        {
                            AutomationElement el = foundTabElements[i];
                            string rawName = (el.Current.Name ?? string.Empty).Trim();
                            if (string.IsNullOrWhiteSpace(rawName))
                                continue;

                            if (string.Equals(rawName, "Add new tab", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(rawName, "Open a new tab", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            bool isSelected = false;
                            try
                            {
                                object selObj = el.GetCurrentPropertyValue(SelectionItemPattern.IsSelectedProperty, true);
                                if (selObj is bool b)
                                    isSelected = b;
                            }
                            catch
                            {
                            }

                            AutomationElement closeBtn = FindCloseButtonInTab(el);
                            string cleanTitle = CleanTabTitle(rawName, appKey, out bool isPinned);

                            System.Windows.Media.ImageSource tabIcon = null;
                            if (windowBmp != null)
                            {
                                try
                                {
                                    System.Windows.Rect tabRect = el.Current.BoundingRectangle;
                                    tabIcon = CropTabFaviconFromWindow(windowBmp, winRect, tabRect, appKey, isPinned, dpiScale);
                                }
                                catch
                                {
                                }
                            }

                            results.Add(new WindowTabEntry
                            {
                                WindowHwnd = hwnd,
                                AppKey = appKey,
                                Title = cleanTitle,
                                IsSelected = isSelected,
                                IsPinned = isPinned,
                                TabIndex = idx++,
                                Icon = tabIcon,
                                Element = el,
                                CloseButtonElement = closeBtn
                            });
                        }
                        catch
                        {
                        }
                    }
                }
                finally
                {
                    windowBmp?.Dispose();
                }
            }
            catch
            {
            }

            return results;
        }

        private static System.Drawing.Bitmap CaptureWindowBitmapForTabIcons(IntPtr hwnd, Win32Interop.RECT winRect)
        {
            int w = winRect.Right - winRect.Left;
            int h = winRect.Bottom - winRect.Top;
            if (w < 64 || h < 48 || w > 8192 || h > 8192)
                return null;

            System.Drawing.Bitmap bmp = null;
            try
            {
                bmp = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                bool ok;
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                {
                    IntPtr hdc = g.GetHdc();
                    try
                    {
                        ok = Win32Interop.PrintWindow(hwnd, hdc, 0x00000002 /* PW_RENDERFULLCONTENT */);
                    }
                    finally
                    {
                        g.ReleaseHdc(hdc);
                    }
                }

                if (!ok)
                {
                    bmp.Dispose();
                    return null;
                }
                return bmp;
            }
            catch
            {
                bmp?.Dispose();
                return null;
            }
        }

        private static System.Windows.Media.ImageSource CropTabFaviconFromWindow(
            System.Drawing.Bitmap windowBmp,
            Win32Interop.RECT winRect,
            System.Windows.Rect tabRect,
            string appKey,
            bool isPinned,
            double dpiScale)
        {
            if (windowBmp == null || tabRect.IsEmpty || double.IsNaN(tabRect.Left) || tabRect.Width < 14 || tabRect.Height < 14)
                return null;

            int iconSize = Math.Max(14, (int)Math.Round(16.0 * dpiScale));
            int relLeft = (int)Math.Round(tabRect.Left - winRect.Left);
            int relTop = (int)Math.Round(tabRect.Top - winRect.Top);
            int tabW = (int)Math.Round(tabRect.Width);
            int tabH = (int)Math.Round(tabRect.Height);

            // Pinned / compact tabs center their favicon; normal browser tabs have a curved left edge (~15dp inset)
            double leftInsetDp = (string.Equals(appKey, "msedge", StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(appKey, "chrome", StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(appKey, "brave", StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(appKey, "firefox", StringComparison.OrdinalIgnoreCase))
                ? 15.0
                : 10.0;
            int cropX = (isPinned || tabW <= (int)Math.Round(48.0 * dpiScale))
                ? relLeft + (tabW - iconSize) / 2
                : relLeft + (int)Math.Round(leftInsetDp * dpiScale);
            int cropY = relTop + (tabH - iconSize) / 2;

            if (cropX < 0 || cropY < 0 || cropX + iconSize > windowBmp.Width || cropY + iconSize > windowBmp.Height)
                return null;

            using (var cropped = new System.Drawing.Bitmap(iconSize, iconSize, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
            {
                using (var g = System.Drawing.Graphics.FromImage(cropped))
                {
                    g.DrawImage(
                        windowBmp,
                        new System.Drawing.Rectangle(0, 0, iconSize, iconSize),
                        new System.Drawing.Rectangle(cropX, cropY, iconSize, iconSize),
                        System.Drawing.GraphicsUnit.Pixel);
                }

                IntPtr hBitmap = cropped.GetHbitmap();
                try
                {
                    var src = System.Windows.Interop.Imaging.CreateBitmapSourceFromHBitmap(
                        hBitmap,
                        IntPtr.Zero,
                        System.Windows.Int32Rect.Empty,
                        System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
                    src.Freeze();
                    return src;
                }
                finally
                {
                    Win32Interop.DeleteObject(hBitmap);
                }
            }
        }

        /// <summary>
        /// Walks only the native browser/app chrome tree using ControlViewWalker, explicitly pruning
        /// ControlType.Document (web page content) so only genuine app tabs are collected and traversal stays fast.
        /// </summary>
        private static void CollectChromeTabItems(
            AutomationElement node,
            List<AutomationElement> collected,
            int depth,
            int maxDepth,
            CancellationToken token)
        {
            if (node == null || depth > maxDepth || token.IsCancellationRequested || collected.Count >= 32)
                return;

            ControlType ct;
            try
            {
                ct = node.Current.ControlType;
            }
            catch
            {
                return;
            }

            // Never enter web content (Chromium/Firefox/WebView2 Document subtrees)
            if (ct == ControlType.Document)
                return;

            if (ct == ControlType.TabItem)
            {
                collected.Add(node);
                return;
            }

            // Once we hit the chrome's Tab strip container, collect its TabItem descendants directly
            if (ct == ControlType.Tab)
            {
                try
                {
                    AutomationElementCollection items = node.FindAll(
                        TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem));
                    if (items != null)
                    {
                        for (int i = 0; i < items.Count && collected.Count < 32; i++)
                        {
                            collected.Add(items[i]);
                        }
                    }
                }
                catch
                {
                }
                return;
            }

            try
            {
                AutomationElement child = TreeWalker.ControlViewWalker.GetFirstChild(node);
                int guard = 0;
                while (child != null && guard++ < 64 && !token.IsCancellationRequested && collected.Count < 32)
                {
                    CollectChromeTabItems(child, collected, depth + 1, maxDepth, token);
                    // Stop searching sibling subtrees once we've found the app's tab strip
                    if (collected.Count > 0 && depth <= 2)
                        break;
                    child = TreeWalker.ControlViewWalker.GetNextSibling(child);
                }
            }
            catch
            {
            }
        }

        private static AutomationElement FindCloseButtonInTab(AutomationElement tabEl)
        {
            try
            {
                AutomationElementCollection buttons = tabEl.FindAll(
                    TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
                if (buttons == null)
                    return null;

                for (int i = 0; i < buttons.Count; i++)
                {
                    string name = buttons[i].Current.Name ?? string.Empty;
                    if (name.IndexOf("Close", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return buttons[i];
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        private static string CleanTabTitle(string rawName, string appKey, out bool isPinned)
        {
            isPinned = false;
            if (string.IsNullOrWhiteSpace(rawName))
                return string.Empty;

            string title = rawName.Trim();

            // Strip trailing Edge/Chrome accessibility status suffixes iteratively
            bool changed = true;
            while (changed)
            {
                changed = false;

                // e.g. " - Memory usage - 141 MB" or " - Memory usage - 1.2 GB"
                int memIdx = title.LastIndexOf(" - Memory usage", StringComparison.OrdinalIgnoreCase);
                if (memIdx > 0)
                {
                    title = title.Substring(0, memIdx).Trim();
                    changed = true;
                    continue;
                }

                if (title.EndsWith(" - Pinned", StringComparison.OrdinalIgnoreCase))
                {
                    isPinned = true;
                    title = title.Substring(0, title.Length - " - Pinned".Length).Trim();
                    changed = true;
                    continue;
                }

                string[] suffixes = new[]
                {
                    " - Audio playing",
                    " - Audio muted",
                    " - Video playing",
                    " - Tab muted",
                    " - High memory usage",
                    " - Sleeping tab",
                    " - Microsoft Edge",
                    " - Google Chrome",
                    " - Brave",
                    " - Mozilla Firefox",
                    " - File Explorer"
                };

                for (int i = 0; i < suffixes.Length; i++)
                {
                    if (title.EndsWith(suffixes[i], StringComparison.OrdinalIgnoreCase) &&
                        title.Length > suffixes[i].Length + 1)
                    {
                        title = title.Substring(0, title.Length - suffixes[i].Length).Trim();
                        changed = true;
                        break;
                    }
                }
            }

            return title;
        }

        public static void ActivateTabAsync(WindowTabEntry tab)
        {
            if (tab == null || tab.WindowHwnd == IntPtr.Zero)
                return;

            bool wasMinimized = Win32Interop.IsIconic(tab.WindowHwnd);
            Win32Interop.ActivateAndRestoreWindow(tab.WindowHwnd);

            Task.Run(() =>
            {
                try
                {
                    if (wasMinimized)
                    {
                        Thread.Sleep(110);
                    }

                    if (TrySelectElement(tab.Element))
                        return;

                    // If the AutomationElement went stale while minimized, re-locate by index/title
                    List<WindowTabEntry> fresh = ReadTabsViaUiAutomation(tab.WindowHwnd, tab.AppKey, CancellationToken.None);
                    WindowTabEntry match = fresh.FirstOrDefault(t =>
                        string.Equals(t.Title, tab.Title, StringComparison.OrdinalIgnoreCase)) ??
                        (tab.TabIndex >= 0 && tab.TabIndex < fresh.Count ? fresh[tab.TabIndex] : null);

                    if (match != null)
                    {
                        TrySelectElement(match.Element);
                    }
                }
                catch
                {
                }
            });
        }

        public static void CloseTabAsync(WindowTabEntry tab, Action onCompleted = null)
        {
            if (tab == null || tab.CloseButtonElement == null)
                return;

            Task.Run(() =>
            {
                try
                {
                    if (tab.CloseButtonElement.TryGetCurrentPattern(InvokePattern.Pattern, out object patternObj) &&
                        patternObj is InvokePattern invoke)
                    {
                        invoke.Invoke();
                        InvalidateCacheForWindow(tab.WindowHwnd);
                    }
                }
                catch
                {
                }
                finally
                {
                    onCompleted?.Invoke();
                }
            });
        }

        private static bool TrySelectElement(AutomationElement el)
        {
            if (el == null)
                return false;

            try
            {
                if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object selObj) &&
                    selObj is SelectionItemPattern sel)
                {
                    sel.Select();
                    return true;
                }
            }
            catch
            {
            }

            try
            {
                if (el.TryGetCurrentPattern(InvokePattern.Pattern, out object invObj) &&
                    invObj is InvokePattern inv)
                {
                    inv.Invoke();
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private static List<WindowTabEntry> TryGetCachedTabs(IntPtr hwnd, int maxAgeMs)
        {
            lock (CacheLock)
            {
                if (TabCache.TryGetValue(hwnd, out CachedTabSnapshot snap) &&
                    snap?.Tabs != null &&
                    (maxAgeMs == int.MaxValue || Math.Abs(Environment.TickCount - snap.CapturedTick) <= maxAgeMs))
                {
                    return snap.Tabs;
                }
            }
            return null;
        }

        private static void StoreCachedTabs(IntPtr hwnd, List<WindowTabEntry> tabs)
        {
            lock (CacheLock)
            {
                TabCache[hwnd] = new CachedTabSnapshot
                {
                    Tabs = tabs,
                    CapturedTick = Environment.TickCount
                };

                // Prune closed HWNDs lazily
                if (TabCache.Count > 24)
                {
                    foreach (IntPtr key in TabCache.Keys.ToList())
                    {
                        if (!Win32Interop.IsWindow(key))
                        {
                            TabCache.Remove(key);
                        }
                    }
                }
            }
        }

        private static void InvalidateCacheForWindow(IntPtr hwnd)
        {
            lock (CacheLock)
            {
                TabCache.Remove(hwnd);
            }
        }
    }
}
