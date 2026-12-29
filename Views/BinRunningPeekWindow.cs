using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shell;
using System.Windows.Threading;
using WinBins.Interop;
using WinBins.Models;
using WinBins.Services;

namespace WinBins.Views
{
    /// <summary>
    /// Compact Windows 11 Acrylic hover peek strip above a taskbar Bin showing only its currently open windows,
    /// with 1-click focus/minimize toggle and per-window graceful close (×) without stealing active focus on hover.
    /// </summary>
    public sealed class BinRunningPeekWindow : Window
    {
        private readonly ConfigService _configService;
        private readonly IconService _iconService;
        private readonly RunningAppsTaskbarManager _runningAppsManager;
        private readonly TaskbarBinHostManager _taskbarManager;
        private readonly Action<BinGroup, System.Drawing.Point> _onOpenBinRequested;
        private readonly Action _onOpenAdminSettingsRequested;

        private readonly Border _outerBorder;
        private readonly Grid _animRoot;
        private readonly TranslateTransform _slideTransform;
        private readonly Border _accentDot;
        private readonly Border _backBtn;
        private readonly Image _headerAppIcon;
        private readonly TextBlock _headerTitle;
        private readonly Border _countBadge;
        private readonly TextBlock _countBadgeText;
        private readonly StackPanel _rowsPanel;
        private readonly ScrollViewer _rowsScroll;
        private readonly Border _statusHintBanner;
        private readonly TextBlock _statusHintText;
        private DispatcherTimer _statusHintTimer;

        private readonly Action _themeChangedHandler;
        private readonly DispatcherTimer _dismissTimer;
        private readonly List<Tuple<IntPtr, FrameworkElement>> _pendingThumbHosts = new List<Tuple<IntPtr, FrameworkElement>>();
        private readonly List<Tuple<IntPtr, IntPtr, FrameworkElement>> _activeThumbnails = new List<Tuple<IntPtr, IntPtr, FrameworkElement>>();
        private BinGroup _currentBin;
        private BinRunningAppSummary _activeGroupedApp;
        private bool _isShowingTabsView;
        private System.Drawing.Point _lastAnchorPx;
        private IntPtr _priorForegroundHwnd;
        private int _outsideStartTick;
        private CancellationTokenSource _tabLoadCts;

        private void CancelPendingTabLoads()
        {
            try { _tabLoadCts?.Cancel(); } catch { }
            try { _tabLoadCts?.Dispose(); } catch { }
            _tabLoadCts = null;
        }

        private BinPeekStyle GetEffectivePeekStyle()
        {
            if (_configService.Current == null)
                return BinPeekStyle.Split;
            return _configService.Current.PeekStyle;
        }

        private void ApplyRoundedThumbnailOrDwmFallback(Border host, RunningWindowEntry win, int dipWidth, int dipHeight)
        {
            if (host == null || win == null)
                return;

            // Capture at 2x for crisp HiDPI rendering inside a true anti-aliased rounded Border;
            // minimized or protected windows automatically fall back to live DwmRegisterThumbnail.
            if (!win.IsMinimized)
            {
                var bmp = Win32Interop.TryCaptureWindowThumbnailBitmapSource(win.Hwnd, dipWidth * 2, dipHeight * 2);
                if (bmp != null)
                {
                    var brush = new ImageBrush(bmp)
                    {
                        Stretch = Stretch.UniformToFill,
                        AlignmentX = AlignmentX.Center,
                        AlignmentY = AlignmentY.Top
                    };
                    RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.HighQuality);
                    host.Background = brush;
                    return;
                }
            }

            _pendingThumbHosts.Add(Tuple.Create(win.Hwnd, (FrameworkElement)host));
        }

        public BinRunningPeekWindow(
            ConfigService configService,
            IconService iconService,
            RunningAppsTaskbarManager runningAppsManager,
            TaskbarBinHostManager taskbarManager,
            Action<BinGroup, System.Drawing.Point> onOpenBinRequested = null,
            Action onOpenAdminSettingsRequested = null)
        {
            _configService = configService;
            _iconService = iconService;
            _runningAppsManager = runningAppsManager;
            _taskbarManager = taskbarManager;
            _onOpenBinRequested = onOpenBinRequested;
            _onOpenAdminSettingsRequested = onOpenAdminSettingsRequested;

            Title = "Bin Open Windows";
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            SizeToContent = SizeToContent.WidthAndHeight;
            Background = Brushes.Transparent;
            Foreground = FluentTheme.TextPrimary;
            FontFamily = FluentTheme.BodyFont;

            WindowChrome.SetWindowChrome(this, new WindowChrome
            {
                CaptionHeight = 0,
                ResizeBorderThickness = new Thickness(0),
                GlassFrameThickness = new Thickness(-1),
                CornerRadius = new CornerRadius(0)
            });

            SourceInitialized += (_, __) =>
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero)
                {
                    long exStyle = Win32Interop.GetWindowLongPtrW(hwnd, Win32Interop.GWL_EXSTYLE).ToInt64();
                    exStyle |= Win32Interop.WS_EX_TOOLWINDOW | Win32Interop.WS_EX_NOACTIVATE;
                    Win32Interop.SetWindowLongPtrW(hwnd, Win32Interop.GWL_EXSTYLE, new IntPtr(exStyle));

                    ApplyDwmStyling(hwnd);
                    int one = 1;
                    Win32Interop.DwmSetWindowAttribute(hwnd, Win32Interop.DWMWA_DISALLOW_PEEK, ref one, sizeof(int));
                    Win32Interop.DwmSetWindowAttribute(hwnd, Win32Interop.DWMWA_EXCLUDED_FROM_PEEK, ref one, sizeof(int));
                }
            };

            _themeChangedHandler = () =>
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    IntPtr hwnd = new WindowInteropHelper(this).Handle;
                    if (hwnd != IntPtr.Zero)
                    {
                        ApplyDwmStyling(hwnd);
                    }
                    if (IsVisible && _currentBin != null)
                    {
                        RebuildRows();
                    }
                }));
            };
            FluentTheme.ThemeChanged += _themeChangedHandler;
            Closed += (_, __) => FluentTheme.ThemeChanged -= _themeChangedHandler;

            _dismissTimer = new DispatcherTimer(DispatcherPriority.Input)
            {
                Interval = TimeSpan.FromMilliseconds(55)
            };
            _dismissTimer.Tick += DismissTimer_Tick;

            _slideTransform = new TranslateTransform(0, 0);
            _animRoot = new Grid { RenderTransform = _slideTransform };

            _outerBorder = new Border
            {
                Background = FluentTheme.PopupBg,
                BorderBrush = FluentTheme.SubtleBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(8, 7, 8, 7),
                MinWidth = 216,
                MaxWidth = 310
            };

            var rootStack = new StackPanel();

            // Header bar: [Accent Dot] Open in <Bin>        [N] [Open Bin icon-button]
            var headerDock = new DockPanel
            {
                LastChildFill = true,
                Margin = new Thickness(4, 2, 2, 6)
            };

            var openBinIconBtn = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(5),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0),
                ToolTip = L.T("peek.openBin"),
                Child = FluentTheme.CreateFluentIcon("\uE8A7", 11.5, FluentTheme.TextSecondary)
            };
            openBinIconBtn.MouseEnter += (_, __) => openBinIconBtn.Background = FluentTheme.SubtleHoverBg;
            openBinIconBtn.MouseLeave += (_, __) => openBinIconBtn.Background = Brushes.Transparent;
            openBinIconBtn.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                BinGroup target = _currentBin;
                System.Drawing.Point anchor = _lastAnchorPx;
                HidePeek();
                if (target != null)
                {
                    _onOpenBinRequested?.Invoke(target, anchor);
                }
            };
            DockPanel.SetDock(openBinIconBtn, Dock.Right);
            headerDock.Children.Add(openBinIconBtn);

            _countBadgeText = new TextBlock
            {
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = FluentTheme.TextPrimary,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            _countBadge = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(6, 1, 6, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
                Child = _countBadgeText
            };
            DockPanel.SetDock(_countBadge, Dock.Right);
            headerDock.Children.Add(_countBadge);

            var titleRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };

            _backBtn = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(5),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(-2, 0, 5, 0),
                Visibility = Visibility.Collapsed,
                ToolTip = "Back to open windows",
                Child = FluentTheme.CreateFluentIcon("\uE72B", 11, FluentTheme.TextPrimary)
            };
            _backBtn.MouseEnter += (_, __) => _backBtn.Background = FluentTheme.SubtleHoverBg;
            _backBtn.MouseLeave += (_, __) => _backBtn.Background = Brushes.Transparent;
            _backBtn.MouseLeftButtonDown += (_, e) => e.Handled = true;
            _backBtn.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                ReturnToWindowListView();
            };
            titleRow.Children.Add(_backBtn);

            _headerAppIcon = new Image
            {
                Width = 14,
                Height = 14,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
                Visibility = Visibility.Collapsed
            };
            RenderOptions.SetBitmapScalingMode(_headerAppIcon, BitmapScalingMode.HighQuality);
            titleRow.Children.Add(_headerAppIcon);

            _accentDot = new Border
            {
                Width = 6,
                Height = 6,
                CornerRadius = new CornerRadius(3),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            };
            titleRow.Children.Add(_accentDot);

            _headerTitle = new TextBlock
            {
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = FluentTheme.TextMuted,
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 195,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            titleRow.Children.Add(_headerTitle);
            headerDock.Children.Add(titleRow);

            rootStack.Children.Add(headerDock);

            _rowsPanel = new StackPanel();
            _rowsScroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                MaxHeight = 260,
                FocusVisualStyle = null,
                Content = _rowsPanel
            };
            _rowsScroll.ScrollChanged += (_, __) => UpdateDwmThumbnailRects();
            Closed += (_, __) => ClearActiveThumbnails();
            rootStack.Children.Add(_rowsScroll);

            var hintGrid = new Grid();
            hintGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            hintGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _statusHintText = new TextBlock
            {
                FontSize = 11,
                Foreground = FluentTheme.TextPrimary,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(_statusHintText, 0);
            hintGrid.Children.Add(_statusHintText);

            var openSettingsBtn = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(55, 255, 185, 0)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(145, 255, 185, 0)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8, 3.5, 8, 3.5),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand,
                Child = new TextBlock
                {
                    Text = L.T("peek.openSettings"),
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = FluentTheme.TextPrimary,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            openSettingsBtn.MouseEnter += (_, __) => openSettingsBtn.Background = new SolidColorBrush(Color.FromArgb(90, 255, 185, 0));
            openSettingsBtn.MouseLeave += (_, __) => openSettingsBtn.Background = new SolidColorBrush(Color.FromArgb(55, 255, 185, 0));
            openSettingsBtn.MouseLeftButtonDown += (_, e) => e.Handled = true;
            openSettingsBtn.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                HidePeek();
                _onOpenAdminSettingsRequested?.Invoke();
            };
            Grid.SetColumn(openSettingsBtn, 1);
            hintGrid.Children.Add(openSettingsBtn);

            _statusHintBanner = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(34, 255, 185, 0)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(115, 255, 185, 0)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(2, 6, 2, 0),
                Visibility = Visibility.Collapsed,
                Child = hintGrid
            };
            rootStack.Children.Add(_statusHintBanner);

            _animRoot.Children.Add(rootStack);
            _outerBorder.Child = _animRoot;
            Content = _outerBorder;
        }

        private void ApplyDwmStyling(IntPtr hwnd)
        {
            BinBackdropStyle backdrop = _configService.Current?.FlyoutBackdrop ?? BinBackdropStyle.Acrylic;
            int opacity = _configService.Current?.FlyoutOpacityPercent ?? 82;
            Win32Interop.ApplyFlyoutBackdropAndOpacity(
                hwnd,
                (int)backdrop,
                opacity,
                FluentTheme.IsLightThemeActive);
        }

        public bool TryShowForBin(BinGroup bin, System.Drawing.Point anchorScreenPx)
        {
            if (bin == null || _runningAppsManager == null)
                return false;

            List<BinRunningAppSummary> running = _runningAppsManager.GetRunningAppsForBin(bin);
            if (running.Count == 0)
            {
                if (IsVisible && string.Equals(_currentBin?.Id, bin.Id, StringComparison.OrdinalIgnoreCase))
                {
                    HidePeek();
                }
                return false;
            }

            if (IsVisible && string.Equals(_currentBin?.Id, bin.Id, StringComparison.OrdinalIgnoreCase))
            {
                _outsideStartTick = 0;
                return true;
            }

            IntPtr fg = Win32Interop.GetForegroundWindow();
            IntPtr ownHwnd = new WindowInteropHelper(this).Handle;
            if (fg != IntPtr.Zero && fg != ownHwnd)
            {
                _priorForegroundHwnd = fg;
            }

            _currentBin = bin;
            _lastAnchorPx = anchorScreenPx;
            _outsideStartTick = 0;

            Win32Interop.DismissTaskbarThumbnailWindows(anchorScreenPx, cancelTrayHoverTooltip: true);
            RebuildRows(running);

            if (!IsVisible)
            {
                Opacity = 0;
                Show();
            }

            UpdateLayout();
            PositionAboveAnchor(anchorScreenPx);
            Opacity = 1;

            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                ApplyDwmStyling(hwnd);
            }

            bool useThumbnails = GetEffectivePeekStyle() != BinPeekStyle.List;
            if (useThumbnails)
            {
                _slideTransform.Y = 0;
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(SyncDwmThumbnails));
            }
            else
            {
                PlayEntranceAnimation();
            }

            _dismissTimer.Start();
            return true;
        }

        public void HidePeek()
        {
            _dismissTimer.Stop();
            _outsideStartTick = 0;
            try { _statusHintTimer?.Stop(); } catch { }
            if (_statusHintBanner != null)
                _statusHintBanner.Visibility = Visibility.Collapsed;
            CancelPendingTabLoads();
            ClearActiveThumbnails();
            if (IsVisible)
            {
                Hide();
            }
            _rowsPanel.Children.Clear();
            _currentBin = null;
            _activeGroupedApp = null;
            _isShowingTabsView = false;
        }

        private void ClearActiveThumbnails()
        {
            foreach (var entry in _activeThumbnails)
            {
                if (entry.Item1 != IntPtr.Zero)
                {
                    try { Win32Interop.DwmUnregisterThumbnail(entry.Item1); } catch { }
                }
            }
            _activeThumbnails.Clear();
            _pendingThumbHosts.Clear();
        }

        private void SyncDwmThumbnails()
        {
            IntPtr destHwnd = new WindowInteropHelper(this).Handle;
            if (destHwnd == IntPtr.Zero || !IsVisible)
                return;

            // Unregister previous handles before registering fresh ones
            foreach (var entry in _activeThumbnails)
            {
                if (entry.Item1 != IntPtr.Zero)
                {
                    try { Win32Interop.DwmUnregisterThumbnail(entry.Item1); } catch { }
                }
            }
            _activeThumbnails.Clear();

            foreach (var hostEntry in _pendingThumbHosts)
            {
                IntPtr srcHwnd = hostEntry.Item1;
                FrameworkElement host = hostEntry.Item2;
                if (srcHwnd == IntPtr.Zero || !Win32Interop.IsWindow(srcHwnd) || host == null)
                    continue;

                if (Win32Interop.DwmRegisterThumbnail(destHwnd, srcHwnd, out IntPtr thumbHandle) == 0 &&
                    thumbHandle != IntPtr.Zero)
                {
                    _activeThumbnails.Add(Tuple.Create(thumbHandle, srcHwnd, host));
                }
            }

            UpdateDwmThumbnailRects();
        }

        private void UpdateDwmThumbnailRects()
        {
            if (_activeThumbnails.Count == 0 || !IsVisible)
                return;

            PresentationSource source = PresentationSource.FromVisual(this);
            Matrix toDevice = source?.CompositionTarget?.TransformToDevice ?? Matrix.Identity;
            double dpiX = toDevice.M11 > 0 ? toDevice.M11 : 1.0;
            double dpiY = toDevice.M22 > 0 ? toDevice.M22 : 1.0;

            Point scrollTopLeft = _rowsScroll.TransformToAncestor(this).Transform(new Point(0, 0));
            Rect visibleScrollBounds = new Rect(
                scrollTopLeft.X,
                scrollTopLeft.Y,
                _rowsScroll.ViewportWidth > 0 ? _rowsScroll.ViewportWidth : _rowsScroll.ActualWidth,
                _rowsScroll.ViewportHeight > 0 ? _rowsScroll.ViewportHeight : _rowsScroll.ActualHeight);

            foreach (var entry in _activeThumbnails)
            {
                IntPtr thumbHandle = entry.Item1;
                FrameworkElement host = entry.Item3;
                if (thumbHandle == IntPtr.Zero || host == null || host.ActualWidth <= 2 || host.ActualHeight <= 2)
                    continue;

                try
                {
                    Point topLeftDip = host.TransformToAncestor(this).Transform(new Point(0, 0));
                    Rect hostRectDip = new Rect(topLeftDip.X, topLeftDip.Y, host.ActualWidth, host.ActualHeight);

                    // Hide thumbnail if scrolled outside either horizontal (Cards) or vertical (Split) scroll viewport
                    // so DWM thumbnails never bleed over the header bar or bottom status hint banner.
                    bool horizOk = visibleScrollBounds.Width <= 0 ||
                                   (hostRectDip.Left >= visibleScrollBounds.Left - 2 &&
                                    hostRectDip.Right <= visibleScrollBounds.Right + 2);
                    bool vertOk = visibleScrollBounds.Height <= 0 ||
                                  (hostRectDip.Top >= visibleScrollBounds.Top - 2 &&
                                   hostRectDip.Bottom <= visibleScrollBounds.Bottom + 2);
                    bool fullyVisible = horizOk && vertOk;

                    if (!fullyVisible)
                    {
                        var hideProps = new Win32Interop.DWM_THUMBNAIL_PROPERTIES
                        {
                            dwFlags = Win32Interop.DWM_TNP_VISIBLE,
                            fVisible = false
                        };
                        Win32Interop.DwmUpdateThumbnailProperties(thumbHandle, ref hideProps);
                        continue;
                    }

                    double boxW = hostRectDip.Width * dpiX;
                    double boxH = hostRectDip.Height * dpiY;
                    double destX = hostRectDip.Left * dpiX;
                    double destY = hostRectDip.Top * dpiY;
                    double destW = boxW;
                    double destH = boxH;

                    // Preserve source window aspect ratio centered neatly inside the preview box
                    if (Win32Interop.DwmQueryThumbnailSourceSize(thumbHandle, out Win32Interop.PSIZE srcSize) == 0 &&
                        srcSize.x > 0 && srcSize.y > 0)
                    {
                        double scale = Math.Min(boxW / srcSize.x, boxH / srcSize.y);
                        destW = Math.Max(16.0, srcSize.x * scale);
                        destH = Math.Max(16.0, srcSize.y * scale);
                        destX += (boxW - destW) / 2.0;
                        destY += (boxH - destH) / 2.0;
                    }

                    var props = new Win32Interop.DWM_THUMBNAIL_PROPERTIES
                    {
                        dwFlags = Win32Interop.DWM_TNP_RECTDESTINATION |
                                  Win32Interop.DWM_TNP_OPACITY |
                                  Win32Interop.DWM_TNP_VISIBLE |
                                  Win32Interop.DWM_TNP_SOURCECLIENTAREAONLY,
                        rcDestination = new Win32Interop.RECT
                        {
                            Left = (int)Math.Round(destX),
                            Top = (int)Math.Round(destY),
                            Right = (int)Math.Round(destX + destW),
                            Bottom = (int)Math.Round(destY + destH)
                        },
                        opacity = 255,
                        fVisible = true,
                        fSourceClientAreaOnly = false
                    };
                    Win32Interop.DwmUpdateThumbnailProperties(thumbHandle, ref props);
                }
                catch
                {
                }
            }
        }

        private bool RebuildRows(List<BinRunningAppSummary> preloaded = null)
        {
            CancelPendingTabLoads();
            _tabLoadCts = new CancellationTokenSource();
            _activeGroupedApp = null;
            _isShowingTabsView = false;
            ClearActiveThumbnails();
            _rowsPanel.Children.Clear();

            if (_currentBin == null)
                return false;

            List<BinRunningAppSummary> running = preloaded ?? _runningAppsManager.GetRunningAppsForBin(_currentBin);
            int totalWindows = running.Sum(r => r.Windows?.Count ?? 0);
            if (totalWindows == 0)
                return false;

            BinPeekStyle style = GetEffectivePeekStyle();
            if (style == BinPeekStyle.Cards)
            {
                _outerBorder.MaxWidth = 920;
                _rowsPanel.Orientation = Orientation.Horizontal;
                _rowsScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
                _rowsScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
                _rowsScroll.MaxHeight = 200;
            }
            else if (style == BinPeekStyle.Split)
            {
                _outerBorder.MaxWidth = 360;
                _rowsPanel.Orientation = Orientation.Vertical;
                _rowsScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
                _rowsScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                _rowsScroll.MaxHeight = 292;
            }
            else
            {
                _outerBorder.MaxWidth = 310;
                _rowsPanel.Orientation = Orientation.Vertical;
                _rowsScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
                _rowsScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                _rowsScroll.MaxHeight = 260;
            }

            Brush binAccent = FluentTheme.GetEffectiveAccentBrush(_currentBin.AccentColorHex);
            _backBtn.Visibility = Visibility.Collapsed;
            _headerAppIcon.Visibility = Visibility.Collapsed;
            _headerAppIcon.Source = null;
            _accentDot.Visibility = Visibility.Visible;
            _accentDot.Background = binAccent;
            _headerTitle.Text = $"Open in {_currentBin.Name}";
            _headerTitle.Foreground = FluentTheme.TextMuted;
            _countBadge.Background = FluentTheme.GetTintedPillBgBrush(_currentBin.AccentColorHex, 42);
            _countBadge.BorderBrush = FluentTheme.GetTintedPillBgBrush(_currentBin.AccentColorHex, 95);
            _countBadge.BorderThickness = new Thickness(1);
            _countBadgeText.Text = totalWindows.ToString();

            bool groupByApp = _configService.Current?.GroupSameAppWindowsInPeek ?? true;
            foreach (BinRunningAppSummary appGroup in running)
            {
                ImageSource iconSrc = _iconService.GetItemImageSource(appGroup.Item);
                if (groupByApp && appGroup.Windows != null && appGroup.Windows.Count >= 2 && style != BinPeekStyle.Cards)
                {
                    RunningWindowEntry primaryWin = PickPrimaryWindow(appGroup.Windows);
                    if (style == BinPeekStyle.Split)
                    {
                        _rowsPanel.Children.Add(CreateCompactThumbnailRow(appGroup.Item, primaryWin, iconSrc, binAccent, groupedApp: appGroup));
                    }
                    else
                    {
                        _rowsPanel.Children.Add(CreateWindowRow(appGroup.Item, primaryWin, iconSrc, binAccent, groupedApp: appGroup));
                    }
                    continue;
                }

                foreach (RunningWindowEntry win in appGroup.Windows)
                {
                    if (style == BinPeekStyle.Cards)
                    {
                        _rowsPanel.Children.Add(CreateThumbnailCard(appGroup.Item, win, iconSrc, binAccent));
                    }
                    else if (style == BinPeekStyle.Split)
                    {
                        _rowsPanel.Children.Add(CreateCompactThumbnailRow(appGroup.Item, win, iconSrc, binAccent));
                    }
                    else
                    {
                        _rowsPanel.Children.Add(CreateWindowRow(appGroup.Item, win, iconSrc, binAccent));
                    }
                }
            }

            _rowsPanel.InvalidateMeasure();
            _rowsScroll.InvalidateMeasure();
            return true;
        }

        private RunningWindowEntry PickPrimaryWindow(List<RunningWindowEntry> windows)
        {
            if (windows == null || windows.Count == 0)
                return null;
            RunningWindowEntry fg = windows.FirstOrDefault(w => (w.Hwnd == _priorForegroundHwnd || w.IsForeground) && !w.IsMinimized);
            if (fg != null) return fg;
            RunningWindowEntry visible = windows.FirstOrDefault(w => !w.IsMinimized);
            return visible ?? windows[0];
        }

        private UIElement CreateCompactThumbnailRow(
            BinItem item,
            RunningWindowEntry win,
            ImageSource iconSrc,
            Brush binAccent,
            BinRunningAppSummary groupedApp = null)
        {
            bool isFocused = (win.Hwnd == _priorForegroundHwnd || win.IsForeground) && !win.IsMinimized;

            Brush idleBg = isFocused
                ? FluentTheme.GetTintedPillBgBrush(_currentBin?.AccentColorHex, 30)
                : FluentTheme.CardBg;
            Brush idleBorder = isFocused
                ? FluentTheme.GetTintedPillBgBrush(_currentBin?.AccentColorHex, 110)
                : FluentTheme.CardBorder;

            var row = new Border
            {
                Width = 336,
                Background = idleBg,
                BorderBrush = idleBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(6, 6, 6, 6),
                Margin = new Thickness(0, 2, 0, 2),
                Cursor = Cursors.Hand
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Small live DWM thumbnail
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // Icon + Title + Status
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Close button

            var thumbHost = new Border
            {
                Width = 86,
                Height = 50,
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Color.FromArgb(26, 0, 0, 0)),
                BorderBrush = FluentTheme.SubtleBorder,
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(thumbHost, 0);
            grid.Children.Add(thumbHost);
            ApplyRoundedThumbnailOrDwmFallback(thumbHost, win, 86, 50);

            var infoStack = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center
            };

            var titleLine = new DockPanel { LastChildFill = true };
            if (iconSrc != null)
            {
                var img = new Image
                {
                    Source = iconSrc,
                    Width = 14,
                    Height = 14,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 6, 0)
                };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                DockPanel.SetDock(img, Dock.Left);
                titleLine.Children.Add(img);
            }

            string displayTitle = string.IsNullOrWhiteSpace(win.Title) ? (item?.Name ?? string.Empty) : win.Title;
            titleLine.Children.Add(new TextBlock
            {
                Text = displayTitle,
                FontSize = 12,
                FontWeight = isFocused ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = FluentTheme.TextPrimary,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            infoStack.Children.Add(titleLine);

            string appLabel = item?.Name ?? string.Empty;
            string statusText = win.IsMinimized ? "Minimized" : (isFocused ? "Active" : string.Empty);
            string subLine = string.IsNullOrEmpty(statusText)
                ? appLabel
                : (string.IsNullOrEmpty(appLabel) ? statusText : $"{appLabel} • {statusText}");

            if (!string.IsNullOrWhiteSpace(subLine))
            {
                var subRow = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 3, 0, 0)
                };

                if (isFocused)
                {
                    subRow.Children.Add(new Border
                    {
                        Width = 6,
                        Height = 6,
                        CornerRadius = new CornerRadius(3),
                        Background = binAccent,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 5, 0)
                    });
                }

                subRow.Children.Add(new TextBlock
                {
                    Text = subLine,
                    FontSize = 10.5,
                    Foreground = FluentTheme.TextMuted,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                infoStack.Children.Add(subRow);
            }

            Grid.SetColumn(infoStack, 1);
            grid.Children.Add(infoStack);

            var closeBtn = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(5),
                Background = Brushes.Transparent,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(6, 0, 0, 0),
                Cursor = Cursors.Hand,
                ToolTip = "Close window",
                Child = FluentTheme.CreateFluentIcon("\uE8BB", 9.5, FluentTheme.TextMuted)
            };
            closeBtn.MouseEnter += (_, __) =>
            {
                closeBtn.Background = new SolidColorBrush(Color.FromArgb(45, 255, 92, 108));
                if (closeBtn.Child is TextBlock tb)
                    tb.Foreground = FluentTheme.DangerBrush;
            };
            closeBtn.MouseLeave += (_, __) =>
            {
                closeBtn.Background = Brushes.Transparent;
                if (closeBtn.Child is TextBlock tb)
                    tb.Foreground = FluentTheme.TextMuted;
            };
            closeBtn.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                if (groupedApp != null && groupedApp.Windows != null && groupedApp.Windows.Count > 1)
                {
                    CloseWindowsGroupAndRefresh(groupedApp.Windows);
                }
                else
                {
                    CloseWindowAndRefresh(win.Hwnd);
                }
            };
            Grid.SetColumn(closeBtn, 2);
            grid.Children.Add(closeBtn);

            row.Child = grid;
            row.MouseEnter += (_, __) => row.Background = FluentTheme.SubtleHoverBg;
            row.MouseLeave += (_, __) => row.Background = idleBg;
            row.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                HidePeek();
                if (isFocused)
                {
                    Win32Interop.MinimizeWindow(win.Hwnd);
                }
                else
                {
                    Win32Interop.ActivateAndRestoreWindow(win.Hwnd);
                }
                _runningAppsManager?.SyncRunningWindows();
            };

            if (groupedApp != null && groupedApp.Windows != null && groupedApp.Windows.Count >= 2)
            {
                AttachAppWindowsDrillDownPill(groupedApp, iconSrc, binAccent, infoStack);
            }
            else
            {
                AttachTabsDrillDownPillIfEnabled(item, win, iconSrc, binAccent, infoStack);
            }
            return row;
        }

        private void AttachAppWindowsDrillDownPill(
            BinRunningAppSummary appGroup,
            ImageSource iconSrc,
            Brush binAccent,
            StackPanel pillHostStack)
        {
            if (appGroup == null || appGroup.Windows == null || appGroup.Windows.Count < 2 || pillHostStack == null)
                return;

            var pillRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            pillRow.Children.Add(new TextBlock
            {
                Text = L.T("peek.windowsCount", appGroup.Windows.Count),
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Foreground = binAccent,
                VerticalAlignment = VerticalAlignment.Center
            });
            pillRow.Children.Add(new TextBlock
            {
                Text = "\uE76C",
                FontFamily = FluentTheme.IconFont,
                FontSize = 8,
                Foreground = binAccent,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0.5, 0, 0)
            });

            var winPill = new Border
            {
                Background = FluentTheme.GetTintedPillBgBrush(_currentBin?.AccentColorHex, 34),
                BorderBrush = FluentTheme.GetTintedPillBgBrush(_currentBin?.AccentColorHex, 90),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(7, 1.5, 6, 1.5),
                Margin = new Thickness(0, 4, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                Cursor = Cursors.Hand,
                Child = pillRow
            };
            winPill.MouseEnter += (_, __) => winPill.Background = FluentTheme.GetTintedPillBgBrush(_currentBin?.AccentColorHex, 58);
            winPill.MouseLeave += (_, __) => winPill.Background = FluentTheme.GetTintedPillBgBrush(_currentBin?.AccentColorHex, 34);
            winPill.MouseLeftButtonDown += (_, e) => e.Handled = true;
            winPill.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                ShowAppWindowsDrillDownView(appGroup, iconSrc, binAccent);
            };
            pillHostStack.Children.Add(winPill);
        }

        private void ShowAppWindowsDrillDownView(BinRunningAppSummary appGroup, ImageSource iconSrc, Brush binAccent)
        {
            if (appGroup == null || appGroup.Windows == null || appGroup.Windows.Count == 0)
                return;

            CancelPendingTabLoads();
            _tabLoadCts = new CancellationTokenSource();
            ClearActiveThumbnails();
            _rowsPanel.Children.Clear();
            _activeGroupedApp = appGroup;
            _isShowingTabsView = false;

            BinPeekStyle style = GetEffectivePeekStyle();
            _outerBorder.MaxWidth = style == BinPeekStyle.Split ? 360 : 310;
            _rowsPanel.Orientation = Orientation.Vertical;
            _rowsScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            _rowsScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            _rowsScroll.MaxHeight = 292;

            _backBtn.Visibility = Visibility.Visible;
            _accentDot.Visibility = Visibility.Collapsed;
            if (iconSrc != null)
            {
                _headerAppIcon.Source = iconSrc;
                _headerAppIcon.Visibility = Visibility.Visible;
            }
            else
            {
                _headerAppIcon.Visibility = Visibility.Collapsed;
            }

            _headerTitle.Text = !string.IsNullOrWhiteSpace(appGroup.Item?.Name) ? appGroup.Item.Name : "Windows";
            _headerTitle.Foreground = FluentTheme.TextPrimary;
            _countBadgeText.Text = appGroup.Windows.Count.ToString();

            foreach (RunningWindowEntry win in appGroup.Windows)
            {
                if (style == BinPeekStyle.Split)
                {
                    _rowsPanel.Children.Add(CreateCompactThumbnailRow(appGroup.Item, win, iconSrc, binAccent, groupedApp: null));
                }
                else
                {
                    _rowsPanel.Children.Add(CreateWindowRow(appGroup.Item, win, iconSrc, binAccent, groupedApp: null));
                }
            }

            _rowsPanel.InvalidateMeasure();
            _rowsScroll.InvalidateMeasure();
            _rowsScroll.ScrollToTop();
            UpdateLayout();
            PositionAboveAnchor(_lastAnchorPx);
            if (style != BinPeekStyle.List)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(SyncDwmThumbnails));
            }
        }

        private void CloseWindowsGroupAndRefresh(List<RunningWindowEntry> windows)
        {
            if (windows == null || windows.Count == 0)
                return;

            bool anyBlocked = false;
            bool anyClosed = false;
            foreach (RunningWindowEntry w in windows)
            {
                if (Win32Interop.CloseWindowGracefully(w.Hwnd))
                    anyClosed = true;
                else
                    anyBlocked = true;
            }

            if (anyBlocked && !anyClosed)
            {
                ShowInlineStatusHint(L.T("peek.adminCloseBlocked"));
                return;
            }
            if (anyBlocked)
            {
                ShowInlineStatusHint(L.T("peek.adminCloseBlocked"));
            }

            var refreshDelay = new DispatcherTimer(DispatcherPriority.Normal)
            {
                Interval = TimeSpan.FromMilliseconds(200)
            };
            refreshDelay.Tick += (_, __) =>
            {
                refreshDelay.Stop();
                _runningAppsManager?.SyncRunningWindows();
                if (!IsVisible || _currentBin == null)
                    return;

                if (!RebuildRows())
                {
                    HidePeek();
                }
                else
                {
                    UpdateLayout();
                    PositionAboveAnchor(_lastAnchorPx);
                    if (GetEffectivePeekStyle() != BinPeekStyle.List)
                    {
                        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(SyncDwmThumbnails));
                    }
                }
            };
            refreshDelay.Start();
        }

        private void ReturnToWindowListView()
        {
            if (!IsVisible || _currentBin == null)
                return;

            if (_isShowingTabsView && _activeGroupedApp != null)
            {
                BinRunningAppSummary parentGroup = _activeGroupedApp;
                ImageSource iconSrc = _iconService.GetItemImageSource(parentGroup.Item);
                Brush binAccent = FluentTheme.GetEffectiveAccentBrush(_currentBin.AccentColorHex);
                ShowAppWindowsDrillDownView(parentGroup, iconSrc, binAccent);
                return;
            }

            if (!RebuildRows())
            {
                HidePeek();
                return;
            }

            UpdateLayout();
            PositionAboveAnchor(_lastAnchorPx);
            if (GetEffectivePeekStyle() != BinPeekStyle.List)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(SyncDwmThumbnails));
            }
        }

        private void AttachTabsDrillDownPillIfEnabled(
            BinItem item,
            RunningWindowEntry win,
            ImageSource iconSrc,
            Brush binAccent,
            StackPanel pillHostStack)
        {
            if (win == null || pillHostStack == null)
                return;

            if (!WindowTabService.IsTabPeekEnabledForWindow(_configService.Current, win.Hwnd, out string appKey))
                return;

            CancellationToken token = _tabLoadCts != null ? _tabLoadCts.Token : CancellationToken.None;

            var pillRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var pillText = new TextBlock
            {
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Foreground = binAccent,
                VerticalAlignment = VerticalAlignment.Center
            };
            var chevronText = new TextBlock
            {
                Text = "\uE76C", // Right chevron ›
                FontFamily = FluentTheme.IconFont,
                FontSize = 8,
                Foreground = binAccent,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0.5, 0, 0)
            };
            pillRow.Children.Add(pillText);
            pillRow.Children.Add(chevronText);

            var tabsPill = new Border
            {
                Background = FluentTheme.GetTintedPillBgBrush(_currentBin?.AccentColorHex, 34),
                BorderBrush = FluentTheme.GetTintedPillBgBrush(_currentBin?.AccentColorHex, 90),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(7, 1.5, 6, 1.5),
                Margin = new Thickness(0, 4, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                Cursor = Cursors.Hand,
                Visibility = Visibility.Collapsed,
                Child = pillRow
            };
            tabsPill.MouseEnter += (_, __) => tabsPill.Background = FluentTheme.GetTintedPillBgBrush(_currentBin?.AccentColorHex, 58);
            tabsPill.MouseLeave += (_, __) => tabsPill.Background = FluentTheme.GetTintedPillBgBrush(_currentBin?.AccentColorHex, 34);
            tabsPill.MouseLeftButtonDown += (_, e) => e.Handled = true;
            pillHostStack.Children.Add(tabsPill);

            List<WindowTabEntry> loadedTabs = null;

            tabsPill.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                if (loadedTabs != null && loadedTabs.Count > 0)
                {
                    ShowTabsDrillDownView(item, win, iconSrc, loadedTabs, appKey, binAccent);
                }
            };

            // Kick off background UIA tab discovery
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                List<WindowTabEntry> tabs = await WindowTabService.GetWindowTabsAsync(win.Hwnd, appKey, token).ConfigureAwait(false);
                if (token.IsCancellationRequested || tabs == null || tabs.Count < 2)
                    return;

                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (token.IsCancellationRequested || !IsVisible)
                        return;

                    loadedTabs = tabs;
                    pillText.Text = L.T("peek.tabsCount", tabs.Count);
                    tabsPill.Visibility = Visibility.Visible;
                    UpdateLayout();
                    PositionAboveAnchor(_lastAnchorPx);
                    UpdateDwmThumbnailRects();
                }));
            }, token);
        }

        private void ShowTabsDrillDownView(
            BinItem item,
            RunningWindowEntry win,
            ImageSource iconSrc,
            List<WindowTabEntry> tabs,
            string appKey,
            Brush binAccent)
        {
            CancelPendingTabLoads();
            _tabLoadCts = new CancellationTokenSource();
            CancellationToken token = _tabLoadCts.Token;
            _isShowingTabsView = true;

            ClearActiveThumbnails();
            _rowsPanel.Children.Clear();

            _outerBorder.MaxWidth = 360;
            _rowsPanel.Orientation = Orientation.Vertical;
            _rowsScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            _rowsScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            _rowsScroll.MaxHeight = 290;

            _backBtn.Visibility = Visibility.Visible;
            _accentDot.Visibility = Visibility.Collapsed;
            if (iconSrc != null)
            {
                _headerAppIcon.Source = iconSrc;
                _headerAppIcon.Visibility = Visibility.Visible;
            }
            else
            {
                _headerAppIcon.Visibility = Visibility.Collapsed;
            }

            _headerTitle.Text = !string.IsNullOrWhiteSpace(item?.Name) ? item.Name : "Tabs";
            _headerTitle.Foreground = FluentTheme.TextPrimary;
            _countBadgeText.Text = tabs.Count.ToString();

            var mutableTabs = new List<WindowTabEntry>(tabs);

            foreach (WindowTabEntry tab in mutableTabs)
            {
                WindowTabEntry capturedTab = tab;
                bool isActive = capturedTab.IsSelected;

                Brush idleBg = isActive
                    ? FluentTheme.GetTintedPillBgBrush(_currentBin?.AccentColorHex, 30)
                    : Brushes.Transparent;

                var tGrid = new Grid();
                tGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                tGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                tGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var leadingStack = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center
                };

                // Always reserve the 3px active-bar slot so all tab icons stay vertically aligned
                leadingStack.Children.Add(new Border
                {
                    Width = 3,
                    Height = 14,
                    CornerRadius = new CornerRadius(1.5),
                    Background = binAccent,
                    Opacity = isActive ? 1.0 : 0.0,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 7, 0)
                });

                if (capturedTab.Icon != null)
                {
                    var favBrush = new ImageBrush(capturedTab.Icon)
                    {
                        Stretch = Stretch.UniformToFill
                    };
                    RenderOptions.SetBitmapScalingMode(favBrush, BitmapScalingMode.HighQuality);
                    leadingStack.Children.Add(new Border
                    {
                        Width = 16,
                        Height = 16,
                        CornerRadius = new CornerRadius(3),
                        Background = favBrush,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 8, 0)
                    });
                }
                else if (capturedTab.IsPinned)
                {
                    var pinGlyph = FluentTheme.CreateFluentIcon("\uE718", 11, FluentTheme.TextMuted);
                    pinGlyph.SetValue(FrameworkElement.WidthProperty, 16.0);
                    pinGlyph.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 8, 0));
                    pinGlyph.Opacity = 0.75;
                    leadingStack.Children.Add(pinGlyph);
                }
                else
                {
                    var dotHolder = new Border
                    {
                        Width = 16,
                        Height = 16,
                        Margin = new Thickness(0, 0, 8, 0),
                        Child = new Border
                        {
                            Width = 5,
                            Height = 5,
                            CornerRadius = new CornerRadius(2.5),
                            Background = FluentTheme.TextMuted,
                            Opacity = 0.45,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center
                        }
                    };
                    leadingStack.Children.Add(dotHolder);
                }

                Grid.SetColumn(leadingStack, 0);
                tGrid.Children.Add(leadingStack);

                var titleTb = new TextBlock
                {
                    Text = capturedTab.Title,
                    FontSize = 12,
                    FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = isActive ? FluentTheme.TextPrimary : FluentTheme.TextSecondary,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                Grid.SetColumn(titleTb, 1);
                tGrid.Children.Add(titleTb);

                Border closeTabBtn = null;
                if (capturedTab.CloseButtonElement != null && !capturedTab.IsPinned)
                {
                    closeTabBtn = new Border
                    {
                        Width = 20,
                        Height = 20,
                        CornerRadius = new CornerRadius(5),
                        Background = Brushes.Transparent,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(6, 0, 0, 0),
                        Cursor = Cursors.Hand,
                        Opacity = 0.55,
                        ToolTip = "Close tab",
                        Child = FluentTheme.CreateFluentIcon("\uE8BB", 9, FluentTheme.TextMuted)
                    };
                    closeTabBtn.MouseEnter += (_, __) =>
                    {
                        closeTabBtn.Opacity = 1.0;
                        closeTabBtn.Background = new SolidColorBrush(Color.FromArgb(45, 255, 92, 108));
                        if (closeTabBtn.Child is TextBlock tb) tb.Foreground = FluentTheme.DangerBrush;
                    };
                    closeTabBtn.MouseLeave += (_, __) =>
                    {
                        closeTabBtn.Opacity = 0.55;
                        closeTabBtn.Background = Brushes.Transparent;
                        if (closeTabBtn.Child is TextBlock tb) tb.Foreground = FluentTheme.TextMuted;
                    };
                    closeTabBtn.MouseLeftButtonDown += (_, e) => e.Handled = true;
                    Grid.SetColumn(closeTabBtn, 2);
                    tGrid.Children.Add(closeTabBtn);
                }

                var tRow = new Border
                {
                    Width = 336,
                    Background = idleBg,
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(8, 7, 6, 7),
                    Margin = new Thickness(0, 1, 0, 1),
                    Cursor = Cursors.Hand,
                    ToolTip = capturedTab.Title,
                    Child = tGrid
                };

                if (closeTabBtn != null)
                {
                    closeTabBtn.MouseLeftButtonUp += (_, e) =>
                    {
                        e.Handled = true;
                        WindowTabService.CloseTabAsync(capturedTab, () =>
                        {
                            Dispatcher.BeginInvoke(new Action(async () =>
                            {
                                if (!IsVisible || token.IsCancellationRequested)
                                    return;
                                await System.Threading.Tasks.Task.Delay(160);
                                if (!IsVisible || token.IsCancellationRequested)
                                    return;
                                List<WindowTabEntry> fresh = await WindowTabService.GetWindowTabsAsync(win.Hwnd, appKey, token);
                                if (!IsVisible || token.IsCancellationRequested)
                                    return;
                                if (fresh.Count < 2)
                                {
                                    ReturnToWindowListView();
                                }
                            }));
                        });

                        mutableTabs.Remove(capturedTab);
                        _rowsPanel.Children.Remove(tRow);
                        if (mutableTabs.Count < 2)
                        {
                            ReturnToWindowListView();
                        }
                        else
                        {
                            _countBadgeText.Text = mutableTabs.Count.ToString();
                            UpdateLayout();
                            PositionAboveAnchor(_lastAnchorPx);
                        }
                    };
                }

                tRow.MouseEnter += (_, __) =>
                {
                    tRow.Background = FluentTheme.SubtleHoverBg;
                    if (closeTabBtn != null) closeTabBtn.Opacity = 0.95;
                };
                tRow.MouseLeave += (_, __) =>
                {
                    tRow.Background = idleBg;
                    if (closeTabBtn != null) closeTabBtn.Opacity = 0.55;
                };
                tRow.MouseLeftButtonDown += (_, e) => e.Handled = true;
                tRow.MouseLeftButtonUp += (_, e) =>
                {
                    e.Handled = true;
                    HidePeek();
                    WindowTabService.ActivateTabAsync(capturedTab);
                    _runningAppsManager?.SyncRunningWindows();
                };

                _rowsPanel.Children.Add(tRow);
            }

            _rowsPanel.InvalidateMeasure();
            _rowsScroll.InvalidateMeasure();
            _rowsScroll.ScrollToTop();
            UpdateLayout();
            PositionAboveAnchor(_lastAnchorPx);
        }

        private Border CreateThumbnailCard(BinItem item, RunningWindowEntry win, ImageSource iconSrc, Brush binAccent)
        {
            bool isFocused = (win.Hwnd == _priorForegroundHwnd || win.IsForeground) && !win.IsMinimized;

            Brush idleBg = isFocused
                ? FluentTheme.GetTintedPillBgBrush(_currentBin?.AccentColorHex, 30)
                : FluentTheme.CardBg;
            Brush idleBorder = isFocused
                ? FluentTheme.GetTintedPillBgBrush(_currentBin?.AccentColorHex, 110)
                : FluentTheme.CardBorder;

            var card = new Border
            {
                Width = 216,
                Background = idleBg,
                BorderBrush = idleBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(8, 6, 8, 8),
                Margin = new Thickness(3, 2, 3, 2),
                Cursor = Cursors.Hand,
                ToolTip = isFocused ? $"{win.Title} (Click to minimize)" : win.Title
            };

            var stack = new StackPanel();

            // Header bar: [16x16 icon] [Window title] [x close]
            var headerGrid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var iconImg = new Image
            {
                Width = 16,
                Height = 16,
                Source = iconSrc,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 7, 0)
            };
            RenderOptions.SetBitmapScalingMode(iconImg, BitmapScalingMode.HighQuality);
            Grid.SetColumn(iconImg, 0);
            headerGrid.Children.Add(iconImg);

            string titleText = !string.IsNullOrWhiteSpace(win.Title) ? win.Title : item.Name;
            var titleBlock = new TextBlock
            {
                Text = titleText,
                FontSize = 11.5,
                FontWeight = isFocused ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = win.IsMinimized ? FluentTheme.TextMuted : FluentTheme.TextPrimary,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(titleBlock, 1);
            headerGrid.Children.Add(titleBlock);

            var closeIcon = new TextBlock
            {
                Text = "\uE711",
                FontFamily = FluentTheme.IconFont,
                FontSize = 9,
                Foreground = FluentTheme.TextMuted,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var closeBtn = new Border
            {
                Width = 20,
                Height = 20,
                CornerRadius = new CornerRadius(4),
                Background = Brushes.Transparent,
                Margin = new Thickness(4, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.65,
                ToolTip = "Close window",
                Child = closeIcon
            };
            closeBtn.MouseEnter += (_, __) =>
            {
                closeBtn.Opacity = 1.0;
                closeBtn.Background = FluentTheme.BrushFromHex("#CC C42B1C".Replace(" ", ""));
                closeIcon.Foreground = Brushes.White;
            };
            closeBtn.MouseLeave += (_, __) =>
            {
                closeBtn.Opacity = 0.65;
                closeBtn.Background = Brushes.Transparent;
                closeIcon.Foreground = FluentTheme.TextMuted;
            };
            closeBtn.MouseLeftButtonDown += (s, e) => e.Handled = true;
            closeBtn.MouseLeftButtonUp += (s, e) =>
            {
                CloseWindowAndRefresh(win.Hwnd);
                e.Handled = true;
            };
            Grid.SetColumn(closeBtn, 2);
            headerGrid.Children.Add(closeBtn);
            stack.Children.Add(headerGrid);

            // Rounded live preview viewport host
            var previewHost = new Border
            {
                Width = 198,
                Height = 114,
                CornerRadius = new CornerRadius(6),
                Background = FluentTheme.BrushFromHex("#18000000"),
                BorderBrush = FluentTheme.SubtleBorder,
                BorderThickness = new Thickness(1)
            };
            ApplyRoundedThumbnailOrDwmFallback(previewHost, win, 198, 114);
            stack.Children.Add(previewHost);

            card.Child = stack;

            card.MouseEnter += (_, __) =>
            {
                card.Background = FluentTheme.GetTintedPillBgBrush(_currentBin?.AccentColorHex, 46);
                card.BorderBrush = FluentTheme.GetTintedPillBgBrush(_currentBin?.AccentColorHex, 125);
                closeBtn.Opacity = 1.0;
            };
            card.MouseLeave += (_, __) =>
            {
                card.Background = idleBg;
                card.BorderBrush = idleBorder;
                closeBtn.Opacity = 0.65;
            };
            card.MouseLeftButtonUp += (s, e) =>
            {
                HidePeek();
                if (isFocused && Win32Interop.IsWindow(win.Hwnd) && !Win32Interop.IsIconic(win.Hwnd))
                {
                    Win32Interop.MinimizeWindow(win.Hwnd);
                }
                else
                {
                    Win32Interop.ActivateAndRestoreWindow(win.Hwnd);
                }
                e.Handled = true;
            };
            card.MouseUp += (s, e) =>
            {
                if (e.ChangedButton == MouseButton.Middle)
                {
                    CloseWindowAndRefresh(win.Hwnd);
                    e.Handled = true;
                }
            };

            return card;
        }

        private UIElement CreateWindowRow(
            BinItem item,
            RunningWindowEntry win,
            ImageSource iconSrc,
            Brush binAccent,
            BinRunningAppSummary groupedApp = null)
        {
            bool isFocused = (win.Hwnd == _priorForegroundHwnd || win.IsForeground) && !win.IsMinimized;

            Brush idleBg = isFocused
                ? FluentTheme.GetTintedPillBgBrush(_currentBin?.AccentColorHex, 28)
                : Brushes.Transparent;
            Brush idleBorder = isFocused
                ? FluentTheme.GetTintedPillBgBrush(_currentBin?.AccentColorHex, 85)
                : Brushes.Transparent;

            var row = new Border
            {
                Background = idleBg,
                BorderBrush = idleBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 6, 6, 6),
                Margin = new Thickness(0, 1, 0, 1),
                Cursor = Cursors.Hand,
                ToolTip = isFocused ? $"{win.Title} (Click to minimize)" : win.Title
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // Left active bar + 20x20 app icon
            var leftWrap = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 9, 0)
            };

            leftWrap.Children.Add(new Border
            {
                Width = 3,
                Height = isFocused ? 14 : 7,
                CornerRadius = new CornerRadius(1.5),
                Background = isFocused ? binAccent : FluentTheme.TextMuted,
                Opacity = isFocused ? 1.0 : 0.65,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            });

            var iconImg = new Image
            {
                Width = 20,
                Height = 20,
                Source = iconSrc,
                VerticalAlignment = VerticalAlignment.Center
            };
            RenderOptions.SetBitmapScalingMode(iconImg, BitmapScalingMode.HighQuality);
            leftWrap.Children.Add(iconImg);
            Grid.SetColumn(leftWrap, 0);
            grid.Children.Add(leftWrap);

            // Center title + optional app name / minimized subtitle
            var textStack = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center
            };

            string primaryTitle = string.IsNullOrWhiteSpace(win.Title) ? item.Name : win.Title;
            textStack.Children.Add(new TextBlock
            {
                Text = primaryTitle,
                FontSize = 12,
                FontWeight = isFocused ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = FluentTheme.TextPrimary,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 215
            });

            bool showSubtitle = win.IsMinimized ||
                                (!string.IsNullOrWhiteSpace(item.Name) &&
                                 !string.Equals(primaryTitle, item.Name, StringComparison.OrdinalIgnoreCase));
            if (showSubtitle)
            {
                string sub = win.IsMinimized ? $"{item.Name} • Minimized" : item.Name;
                textStack.Children.Add(new TextBlock
                {
                    Text = sub,
                    FontSize = 10.5,
                    Foreground = FluentTheme.TextMuted,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 215,
                    Margin = new Thickness(0, 0.5, 0, 0)
                });
            }

            Grid.SetColumn(textStack, 1);
            grid.Children.Add(textStack);

            // Right graceful close (×) button
            var closeIcon = new TextBlock
            {
                Text = "\uE711",
                FontFamily = FluentTheme.IconFont,
                FontSize = 9.5,
                Foreground = FluentTheme.TextMuted,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var closeBtn = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(5),
                Background = Brushes.Transparent,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0),
                Opacity = 0.65,
                ToolTip = $"Close {primaryTitle}",
                Child = closeIcon
            };

            closeBtn.MouseEnter += (_, __) =>
            {
                closeBtn.Opacity = 1.0;
                closeBtn.Background = FluentTheme.SubtleHoverBg;
                closeIcon.Foreground = FluentTheme.DangerBrush;
            };
            closeBtn.MouseLeave += (_, __) =>
            {
                closeBtn.Opacity = 0.65;
                closeBtn.Background = Brushes.Transparent;
                closeIcon.Foreground = FluentTheme.TextMuted;
            };
            closeBtn.MouseLeftButtonDown += (s, e) => e.Handled = true;
            closeBtn.MouseLeftButtonUp += (s, e) =>
            {
                CloseWindowAndRefresh(win.Hwnd);
                e.Handled = true;
            };

            Grid.SetColumn(closeBtn, 2);
            grid.Children.Add(closeBtn);

            row.Child = grid;

            row.MouseEnter += (_, __) =>
            {
                row.Background = FluentTheme.GetTintedPillBgBrush(_currentBin?.AccentColorHex, 44);
                row.BorderBrush = FluentTheme.GetTintedPillBgBrush(_currentBin?.AccentColorHex, 105);
                closeBtn.Opacity = 1.0;
            };
            row.MouseLeave += (_, __) =>
            {
                row.Background = idleBg;
                row.BorderBrush = idleBorder;
                closeBtn.Opacity = 0.65;
            };

            row.MouseLeftButtonUp += (s, e) =>
            {
                HidePeek();
                if (isFocused && Win32Interop.IsWindow(win.Hwnd) && !Win32Interop.IsIconic(win.Hwnd))
                {
                    Win32Interop.MinimizeWindow(win.Hwnd);
                }
                else
                {
                    Win32Interop.ActivateAndRestoreWindow(win.Hwnd);
                }
                e.Handled = true;
            };

            row.MouseUp += (s, e) =>
            {
                if (e.ChangedButton == MouseButton.Middle)
                {
                    CloseWindowAndRefresh(win.Hwnd);
                    e.Handled = true;
                }
            };

            if (groupedApp != null && groupedApp.Windows != null && groupedApp.Windows.Count >= 2)
            {
                AttachAppWindowsDrillDownPill(groupedApp, iconSrc, binAccent, textStack);
            }
            else
            {
                AttachTabsDrillDownPillIfEnabled(item, win, iconSrc, binAccent, textStack);
            }
            return row;
        }

        private void ShowInlineStatusHint(string message)
        {
            if (_statusHintBanner == null || _statusHintText == null || string.IsNullOrWhiteSpace(message))
                return;

            _statusHintText.Text = message;
            _statusHintBanner.Visibility = Visibility.Visible;
            UpdateLayout();
            PositionAboveAnchor(_lastAnchorPx);
            UpdateDwmThumbnailRects();

            if (_statusHintTimer == null)
            {
                _statusHintTimer = new DispatcherTimer(DispatcherPriority.Normal)
                {
                    Interval = TimeSpan.FromMilliseconds(5500)
                };
                _statusHintTimer.Tick += (_, __) =>
                {
                    _statusHintTimer.Stop();
                    if (_statusHintBanner != null)
                    {
                        _statusHintBanner.Visibility = Visibility.Collapsed;
                        if (IsVisible)
                        {
                            UpdateLayout();
                            PositionAboveAnchor(_lastAnchorPx);
                            UpdateDwmThumbnailRects();
                        }
                    }
                };
            }
            _statusHintTimer.Stop();
            _statusHintTimer.Start();
        }

        private void CloseWindowAndRefresh(IntPtr targetHwnd)
        {
            if (!Win32Interop.CloseWindowGracefully(targetHwnd))
            {
                ShowInlineStatusHint(L.T("peek.adminCloseBlocked"));
                return;
            }

            var refreshDelay = new DispatcherTimer(DispatcherPriority.Normal)
            {
                Interval = TimeSpan.FromMilliseconds(180)
            };
            refreshDelay.Tick += (_, __) =>
            {
                refreshDelay.Stop();
                _runningAppsManager?.SyncRunningWindows();
                if (!IsVisible || _currentBin == null)
                    return;

                if (!RebuildRows())
                {
                    HidePeek();
                }
                else
                {
                    UpdateLayout();
                    PositionAboveAnchor(_lastAnchorPx);
                    if (GetEffectivePeekStyle() != BinPeekStyle.List)
                    {
                        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(SyncDwmThumbnails));
                    }
                }
            };
            refreshDelay.Start();
        }

        private void DismissTimer_Tick(object sender, EventArgs e)
        {
            if (!IsVisible || _currentBin == null)
            {
                _dismissTimer.Stop();
                return;
            }

            if (!Win32Interop.GetCursorPos(out Win32Interop.POINT pt))
                return;

            bool insideSafeZone = false;
            bool insideExactPeek = false;
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero && Win32Interop.GetWindowRect(hwnd, out Win32Interop.RECT peekRect))
            {
                if (pt.X >= peekRect.Left && pt.X <= peekRect.Right &&
                    pt.Y >= peekRect.Top && pt.Y <= peekRect.Bottom)
                {
                    insideExactPeek = true;
                }

                const int pad = 16;
                if (pt.X >= peekRect.Left - pad && pt.X <= peekRect.Right + pad &&
                    pt.Y >= peekRect.Top - pad && pt.Y <= peekRect.Bottom + 24)
                {
                    insideSafeZone = true;
                }
            }

            // While drilled into a specific app's Windows or Tabs list, do NOT auto-close on mouse-out;
            // dismiss only on clicking outside the peek or pressing Escape.
            bool inDrillDown = _isShowingTabsView || _activeGroupedApp != null;
            if (inDrillDown)
            {
                _outsideStartTick = 0;
                bool escDown = (Win32Interop.GetAsyncKeyState(0x1B /* VK_ESCAPE */) & 0x8000) != 0;
                bool clickOutside = !insideExactPeek &&
                                    (((Win32Interop.GetAsyncKeyState(Win32Interop.VK_LBUTTON) & 0x8000) != 0) ||
                                     ((Win32Interop.GetAsyncKeyState(0x02 /* VK_RBUTTON */) & 0x8000) != 0));
                if (escDown || clickOutside)
                {
                    HidePeek();
                }
                return;
            }

            bool insideButton = false;
            if (_taskbarManager != null &&
                _taskbarManager.TryGetBinTaskbarRectNearPoint(_currentBin.Id, _lastAnchorPx, out Rect btnRect))
            {
                const double btnPad = 14;
                if (pt.X >= btnRect.Left - btnPad && pt.X <= btnRect.Right + btnPad &&
                    pt.Y >= btnRect.Top - 24 && pt.Y <= btnRect.Bottom + btnPad)
                {
                    insideSafeZone = true;
                    insideButton = true;
                }
            }

            if (insideButton)
            {
                // Suppress any delayed Windows 11 taskbar button title tooltip while hovering the Bin button
                if (Win32Interop.DismissTaskbarThumbnailWindows(_lastAnchorPx, cancelTrayHoverTooltip: false))
                {
                    Win32Interop.DismissTaskbarThumbnailWindows(_lastAnchorPx, cancelTrayHoverTooltip: true);
                }
            }

            if (insideSafeZone)
            {
                _outsideStartTick = 0;
            }
            else
            {
                if (_outsideStartTick == 0)
                {
                    _outsideStartTick = Environment.TickCount;
                }
                else if (Math.Abs(Environment.TickCount - _outsideStartTick) >= 240)
                {
                    HidePeek();
                }
            }
        }

        private void PositionAboveAnchor(System.Drawing.Point anchorPx)
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            uint dpi = hwnd != IntPtr.Zero ? Win32Interop.GetDpiForWindow(hwnd) : 96;
            if (dpi == 0) dpi = 96;
            double scale = dpi / 96.0;

            int popupW = Math.Max(160, (int)Math.Ceiling(ActualWidth * scale));
            int popupH = Math.Max(44, (int)Math.Ceiling(ActualHeight * scale));

            var screen = System.Windows.Forms.Screen.FromPoint(anchorPx);
            System.Drawing.Rectangle bounds = screen.Bounds;
            System.Drawing.Rectangle work = Win32Interop.GetEffectiveWorkArea(anchorPx, screen.WorkingArea, bounds);

            const int margin = 12;
            int targetX;
            int targetY;

            bool taskbarTop = work.Top > bounds.Top + 4;
            bool taskbarLeft = work.Left > bounds.Left + 4;
            bool taskbarRight = work.Right < bounds.Right - 4;

            if (taskbarTop)
            {
                targetX = anchorPx.X - popupW / 2;
                targetY = work.Top + margin;
            }
            else if (taskbarLeft)
            {
                targetX = work.Left + margin;
                targetY = anchorPx.Y - popupH / 2;
            }
            else if (taskbarRight)
            {
                targetX = work.Right - popupW - margin;
                targetY = anchorPx.Y - popupH / 2;
            }
            else
            {
                targetX = anchorPx.X - popupW / 2;
                targetY = work.Bottom - popupH - 10;
            }

            if (targetX < work.Left + margin)
                targetX = work.Left + margin;
            if (targetX + popupW > work.Right - margin)
                targetX = Math.Max(work.Left + margin, work.Right - popupW - margin);

            if (targetY < work.Top + margin)
                targetY = work.Top + margin;
            if (targetY + popupH > work.Bottom - 10)
                targetY = Math.Max(work.Top + margin, work.Bottom - popupH - 10);

            if (hwnd != IntPtr.Zero)
            {
                Win32Interop.SetWindowPos(
                    hwnd,
                    Win32Interop.HWND_TOPMOST,
                    targetX,
                    targetY,
                    0,
                    0,
                    Win32Interop.SWP_NOSIZE | Win32Interop.SWP_SHOWWINDOW | Win32Interop.SWP_NOACTIVATE);
            }
            else
            {
                Left = targetX / scale;
                Top = targetY / scale;
            }
        }

        private void PlayEntranceAnimation()
        {
            var slideAnim = new DoubleAnimation
            {
                From = 8,
                To = 0,
                Duration = TimeSpan.FromMilliseconds(115),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            _slideTransform.BeginAnimation(TranslateTransform.YProperty, slideAnim);

            var fadeAnim = new DoubleAnimation
            {
                From = 0.25,
                To = 1.0,
                Duration = TimeSpan.FromMilliseconds(95)
            };
            _animRoot.BeginAnimation(OpacityProperty, fadeAnim);
        }
    }
}
