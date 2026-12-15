using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SnapClip.App.Native;
using SnapClip.App.Services;
using SnapClip.Core.Models;
using SnapClip.Core.Settings;
using SnapClip.Core.Storage;

namespace SnapClip.App.UI;

public enum PanelTab
{
    Clipboard,
    Phrases
}

public partial class FloatingPanelWindow : Window
{
    private readonly AppSettingsStore _settings;
    private readonly ClipboardRepository _clipRepo;
    private readonly PhraseRepository _phraseRepo;
    private readonly HotkeyService _hotkeys;
    private readonly FocusPasteService _paste;
    private readonly SoundEffectService _sound;
    private readonly Action _onStartScreenshot;
    private readonly Action _onStartRecording;
    private readonly Action _onOpenSettings;

    private PanelTab _activeTab = PanelTab.Phrases;
    private ClipboardFilter _selectedFilter = ClipboardFilter.All;
    private string? _selectedGroupId;
    private int _selectedIndex;
    private bool _isPinned;

    private PhraseItem? _editingPhrase;
    private ShortcutSpec? _editorShortcut;
    private bool _isRecordingEditorShortcut;

    private ClipboardItem? _previewClip;
    private PhraseItem? _previewPhrase;
    private DispatcherTimer? _toastTimer;

    public bool IsPanelVisible => Visibility == Visibility.Visible;

    public FloatingPanelWindow(
        AppSettingsStore settings,
        ClipboardRepository clipRepo,
        PhraseRepository phraseRepo,
        HotkeyService hotkeys,
        FocusPasteService paste,
        SoundEffectService sound,
        Action onStartScreenshot,
        Action onStartRecording,
        Action onOpenSettings)
    {
        InitializeComponent();
        _settings = settings;
        _clipRepo = clipRepo;
        _phraseRepo = phraseRepo;
        _hotkeys = hotkeys;
        _paste = paste;
        _sound = sound;
        _onStartScreenshot = onStartScreenshot;
        _onStartRecording = onStartRecording;
        _onOpenSettings = onOpenSettings;

        Width = Math.Clamp(_settings.Current.LastPanelWidth, 460, 780);
        Height = Math.Clamp(_settings.Current.LastPanelHeight, 360, 820);

        _clipRepo.Changed += () => Dispatcher.BeginInvoke(RefreshListIfVisible);
        _phraseRepo.Changed += () => Dispatcher.BeginInvoke(RefreshListIfVisible);
        _hotkeys.StatusesChanged += () => Dispatcher.BeginInvoke(RefreshListIfVisible);

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.ApplyWindows11GlassAndRoundCorners(hwnd, enableAcrylic: false);
            Win32Interop.MakeToolWindowClickThrough(hwnd, clickThrough: false, noActivate: false);
        };

        Deactivated += (_, _) =>
        {
            if (!_isPinned && !HasOpenModal && !_isRecordingEditorShortcut)
            {
                HidePanel();
            }
        };

        SizeChanged += (_, _) =>
        {
            if (Visibility == Visibility.Visible)
            {
                _settings.Current.LastPanelWidth = ActualWidth;
                _settings.Current.LastPanelHeight = ActualHeight;
                _settings.Save();
            }
        };

        PreviewKeyDown += OnWindowPreviewKeyDown;
    }

    private bool HasOpenModal =>
        PhraseEditorOverlay.Visibility == Visibility.Visible ||
        GroupManagerOverlay.Visibility == Visibility.Visible ||
        DetailPreviewOverlay.Visibility == Visibility.Visible;

    public void Toggle(PanelTab tab)
    {
        if (IsPanelVisible && _activeTab == tab && !_isPinned && !HasOpenModal)
        {
            HidePanel();
            return;
        }
        ShowPanel(tab);
    }

    public void ShowPanel(PanelTab tab)
    {
        _paste.CapturePreviousForegroundWindow();
        _activeTab = tab;
        _selectedIndex = 0;
        SearchBox.Text = string.Empty;
        QuickAddBox.Text = string.Empty;
        CloseAllModals();
        EnsureValidGroup();

        PositionSmartly();
        UpdateHeaderTooltips();
        RefreshAllUi();

        Show();
        Activate();
        SearchBox.Focus();
    }

    public void ShowNewPhraseModal(string? prefillTitle = null, string? prefillContent = null)
    {
        if (!IsPanelVisible) ShowPanel(PanelTab.Phrases);
        else
        {
            _activeTab = PanelTab.Phrases;
            RefreshAllUi();
        }
        OpenPhraseEditor(null, prefillTitle, prefillContent);
    }

    public void HidePanel()
    {
        StopEditorShortcutRecordingIfActive();
        CloseAllModals();
        Hide();
    }

    /// <summary>
    /// 按下单条短语专属全局快捷键时触发：不弹浮窗、等待修饰键松开防串键，直接填入光标处
    /// </summary>
    public void PastePhraseFromGlobalHotkey(PhraseItem phrase)
    {
        _paste.CapturePreviousForegroundWindow();
        string? curClip = null;
        FocusPasteService.RunClipboardAction(() =>
        {
            if (Clipboard.ContainsText()) curClip = Clipboard.GetText();
        });
        var expanded = PhraseTemplateExpander.Expand(phrase.Content, curClip);
        bool restore = _settings.Current.RestoreClipboardAfterPhrasePaste;
        bool shouldHide = IsPanelVisible && !_isPinned;

        _paste.PasteText(expanded, restoreAfter: restore, waitForModifiersRelease: true, dismissPanel: () =>
        {
            if (shouldHide) Dispatcher.Invoke(HidePanel);
        });
        ScreenToastWindow.ShowToast($"已填入「{phrase.DisplayTitle}」", 0.95);
    }

    private void PositionSmartly()
    {
        double dpiX = 1.0, dpiY = 1.0;
        var src = PresentationSource.FromVisual(this);
        if (src?.CompositionTarget is not null)
        {
            dpiX = src.CompositionTarget.TransformToDevice.M11;
            dpiY = src.CompositionTarget.TransformToDevice.M22;
        }

        Win32Interop.GetCursorPos(out var mousePx);
        var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(mousePx.X, mousePx.Y));
        var wa = screen.WorkingArea;
        double waLeft = wa.Left / dpiX;
        double waTop = wa.Top / dpiY;
        double waRight = wa.Right / dpiX;
        double waBottom = wa.Bottom / dpiY;
        double waHeight = waBottom - waTop;

        double w = ActualWidth > 100 ? ActualWidth : Width;
        double h = ActualHeight > 100 ? ActualHeight : Height;
        const double margin = 14;
        const double gap = 14;
        double bottomClearanceTop = waBottom - Math.Min(170, waHeight * 0.22) - h;

        if (!_settings.Current.FollowMouse)
        {
            Left = Math.Clamp(waLeft + (waRight - waLeft - w) / 2.0, waLeft + margin, waRight - w - margin);
            Top = Math.Clamp(Math.Min(bottomClearanceTop, waTop + (waHeight - h) * 0.42), waTop + margin, waBottom - h - margin);
            return;
        }

        double mouseX = mousePx.X / dpiX;
        double mouseY = mousePx.Y / dpiY;
        double desiredY;

        var caret = Win32Interop.TryGetFocusedCaretScreenRect();
        if (caret is { } c)
        {
            double caretTop = c.Y / dpiY;
            double caretBottom = c.Bottom / dpiY;
            if (caretTop - gap - h >= waTop + margin)
                desiredY = caretTop - gap - h;
            else if (caretBottom + gap + h <= waBottom - margin)
                desiredY = caretBottom + gap;
            else
                desiredY = waTop + margin;
        }
        else
        {
            if (mouseY < waTop + waHeight * 0.24)
                desiredY = Math.Min(bottomClearanceTop, mouseY + 34);
            else
                desiredY = Math.Min(mouseY - h - 76, bottomClearanceTop);
        }

        Left = Math.Clamp(mouseX - w * 0.42, waLeft + margin, waRight - w - margin);
        Top = Math.Clamp(desiredY, waTop + margin, waBottom - h - margin);
    }

    private void UpdateHeaderTooltips()
    {
        BtnHeaderShot.ToolTip = $"区域截图 ({_settings.Current.ScreenshotShortcut.DisplayString})";
        BtnHeaderRec.ToolTip = $"录制屏幕 ({_settings.Current.RecordingShortcut.DisplayString})";
        BtnHeaderPin.Background = _isPinned
            ? (Brush)FindResource("AccentCapsuleBrush")
            : Brushes.Transparent;
        BtnHeaderPin.Foreground = _isPinned
            ? Brushes.White
            : (Brush)FindResource("InkSecondary");
    }

    private void RefreshListIfVisible()
    {
        if (IsPanelVisible) RefreshAllUi();
    }

    private void RefreshAllUi()
    {
        EnsureValidGroup();

        bool isClip = _activeTab == PanelTab.Clipboard;
        ApplyTabButtonStyle(TabClipboardBtn, isClip);
        ApplyTabButtonStyle(TabPhrasesBtn, !isClip);

        SearchPlaceholder.Text = isClip ? "搜索剪贴板…" : "搜索短语…";
        PhraseGroupActions.Visibility = isClip ? Visibility.Collapsed : Visibility.Visible;
        BtnClearClipboard.Visibility = isClip ? Visibility.Visible : Visibility.Collapsed;
        QuickAddBar.Visibility = isClip ? Visibility.Collapsed : Visibility.Visible;

        FooterLeftHint.Text = isClip
            ? "单击 / ⏎ 粘贴   ·   Space 预览   ·   ←→ 分类"
            : "单击 / ⏎ 填入   ·   Space 预览   ·   Ctrl+N 快添";

        if (!isClip)
        {
            var gName = CurrentGroupName();
            QuickAddPlaceholder.Text = $"快速添加短语到「{gName}」… 回车直存";
        }

        RebuildCategoryPills();
        RebuildItemRows();
    }

    private void ApplyTabButtonStyle(Button btn, bool active)
    {
        btn.Background = active ? (Brush)FindResource("AccentCapsuleBrush") : Brushes.Transparent;
        btn.Foreground = active ? Brushes.White : (Brush)FindResource("InkSecondary");
    }

    private void RebuildCategoryPills()
    {
        CategoryPillsPanel.Children.Clear();
        if (_activeTab == PanelTab.Clipboard)
        {
            (ClipboardFilter F, string Name)[] filters =
            {
                (ClipboardFilter.All, "全部"),
                (ClipboardFilter.Text, "文字"),
                (ClipboardFilter.Image, "图片"),
                (ClipboardFilter.Link, "链接"),
                (ClipboardFilter.File, "文件"),
                (ClipboardFilter.Pinned, "收藏")
            };
            foreach (var (f, name) in filters)
            {
                bool active = _selectedFilter == f;
                var pill = CreateCategoryPill(name, active, null, () =>
                {
                    _selectedFilter = f;
                    _selectedIndex = 0;
                    RefreshAllUi();
                });
                CategoryPillsPanel.Children.Add(pill);
            }
        }
        else
        {
            foreach (var g in _phraseRepo.Groups)
            {
                bool active = string.IsNullOrEmpty(SearchBox.Text) && _selectedGroupId == g.Id;
                var captured = g;
                var pill = CreateCategoryPill(g.Name, active, g.ColorHex, () =>
                {
                    _selectedGroupId = captured.Id;
                    _selectedIndex = 0;
                    RefreshAllUi();
                });
                CategoryPillsPanel.Children.Add(pill);
            }
        }
    }

    private Button CreateCategoryPill(string text, bool active, string? dotHex, Action onSelect)
    {
        var stack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrWhiteSpace(dotHex))
        {
            var dotColor = active ? Colors.White : TryParseColor(dotHex, Color.FromRgb(99, 91, 255));
            stack.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Width = 6, Height = 6, Fill = new SolidColorBrush(dotColor),
                Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center
            });
        }
        stack.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            FontWeight = active ? FontWeights.SemiBold : FontWeights.Medium,
            Foreground = active ? Brushes.White : (Brush)FindResource("InkPrimary")
        });

        var btn = new Button
        {
            Content = stack,
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(1, 0, 1, 0),
            Background = active ? (Brush)FindResource("AccentCapsuleBrush") : Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand
        };
        btn.Click += (_, _) => onSelect();
        btn.MouseEnter += (_, _) =>
        {
            if (_settings.Current.HoverSwitchCategory && !active && string.IsNullOrEmpty(SearchBox.Text))
            {
                onSelect();
            }
        };
        return btn;
    }

    private void RebuildItemRows()
    {
        ItemsStack.Children.Clear();
        var query = SearchBox.Text ?? string.Empty;

        if (_activeTab == PanelTab.Clipboard)
        {
            var items = _clipRepo.FilteredItems(_selectedFilter, query);
            if (items.Count == 0)
            {
                EmptyStatePanel.Visibility = Visibility.Visible;
                EmptyStateText.Text = string.IsNullOrWhiteSpace(query) ? "剪贴板还是空的，复制任意内容会自动收纳" : "没有匹配的剪贴板记录";
                EmptyQuickSaveBtn.Visibility = Visibility.Collapsed;
                return;
            }
            EmptyStatePanel.Visibility = Visibility.Collapsed;
            _selectedIndex = Math.Clamp(_selectedIndex, 0, items.Count - 1);

            for (int i = 0; i < items.Count; i++)
            {
                ItemsStack.Children.Add(BuildClipboardRow(items[i], i, i == _selectedIndex));
            }
        }
        else
        {
            var items = _phraseRepo.FilteredItems(_selectedGroupId, query);
            if (items.Count == 0)
            {
                EmptyStatePanel.Visibility = Visibility.Visible;
                bool hasSearch = !string.IsNullOrWhiteSpace(query);
                EmptyStateText.Text = hasSearch ? $"没有找到「{query.Trim()}」" : "当前分组还没有短语，可在上方直接输入回车添加";
                EmptyQuickSaveBtn.Visibility = hasSearch ? Visibility.Visible : Visibility.Collapsed;
                EmptyQuickSaveBtn.Content = $"直接存为「{CurrentGroupName()}」短语";
                return;
            }
            EmptyStatePanel.Visibility = Visibility.Collapsed;
            _selectedIndex = Math.Clamp(_selectedIndex, 0, items.Count - 1);

            for (int i = 0; i < items.Count; i++)
            {
                ItemsStack.Children.Add(BuildPhraseRow(items[i], i, i == _selectedIndex));
            }
        }
    }

    private Border BuildClipboardRow(ClipboardItem item, int index, bool isSelected)
    {
        var rowGrid = new Grid();
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 缩略图或类型图标
        UIElement leading;
        if (item.Kind == ClipboardItemKind.Image && _clipRepo.FullImagePath(item) is string imgPath && File.Exists(imgPath))
        {
            var thumb = new BitmapImage();
            try
            {
                thumb.BeginInit();
                thumb.DecodePixelWidth = 96;
                thumb.CacheOption = BitmapCacheOption.OnLoad;
                thumb.UriSource = new Uri(imgPath, UriKind.Absolute);
                thumb.EndInit();
                thumb.Freeze();
            }
            catch { }

            leading = new Border
            {
                Width = 46, Height = 36, CornerRadius = new CornerRadius(7), Margin = new Thickness(0, 0, 10, 0),
                ClipToBounds = true, Background = new SolidColorBrush(Color.FromArgb(20, 0, 0, 0)),
                Child = new Image { Source = thumb, Stretch = Stretch.UniformToFill }
            };
        }
        else
        {
            string glyph = item.Kind switch { ClipboardItemKind.Link => "🔗", ClipboardItemKind.File => "📄", _ => "📝" };
            leading = new Border
            {
                Width = 30, Height = 30, CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 0, 9, 0),
                Background = new SolidColorBrush(Color.FromArgb(22, 99, 91, 255)),
                Child = new TextBlock { Text = glyph, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            };
        }
        Grid.SetColumn(leading, 0);
        rowGrid.Children.Add(leading);

        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        textStack.Children.Add(new TextBlock
        {
            Text = item.PrimaryPreviewText,
            FontSize = 13,
            Foreground = (Brush)FindResource("InkPrimary"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxHeight = 36
        });
        var meta = $"{(item.IsPinned ? "★ " : "")}{(string.IsNullOrEmpty(item.SourceAppName) ? "" : item.SourceAppName + " · ")}{item.DetailMetaText} · {item.RelativeTimeText}";
        textStack.Children.Add(new TextBlock
        {
            Text = meta,
            FontSize = 11,
            Foreground = (Brush)FindResource("InkSecondary"),
            Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(textStack, 1);
        rowGrid.Children.Add(textStack);

        var rightIndex = new TextBlock
        {
            Text = (index + 1).ToString(),
            FontSize = 11, Foreground = (Brush)FindResource("InkTertiary"),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 2, 0)
        };
        Grid.SetColumn(rightIndex, 2);
        rowGrid.Children.Add(rightIndex);

        var border = new Border
        {
            Margin = new Thickness(0, 2, 0, 2),
            Padding = new Thickness(10, 8, 10, 8),
            CornerRadius = new CornerRadius(12),
            Background = isSelected ? (Brush)FindResource("GlassSelectedBg") : Brushes.Transparent,
            BorderBrush = isSelected ? new SolidColorBrush(Color.FromArgb(95, 99, 91, 255)) : Brushes.Transparent,
            BorderThickness = new Thickness(0.9),
            Cursor = Cursors.Hand,
            Child = rowGrid
        };

        border.MouseEnter += (_, _) => { if (!isSelected) border.Background = (Brush)FindResource("GlassHoverBg"); };
        border.MouseLeave += (_, _) => { if (!isSelected) border.Background = Brushes.Transparent; };
        border.MouseLeftButtonUp += (_, _) =>
        {
            _selectedIndex = index;
            PasteClipboardItem(item);
        };
        border.ContextMenu = BuildClipboardContextMenu(item);
        return border;
    }

    private Border BuildPhraseRow(PhraseItem item, int index, bool isSelected)
    {
        var rowGrid = new Grid();
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 0) };
        var pasteDot = new Border
        {
            Width = 22, Height = 22, CornerRadius = new CornerRadius(11),
            Background = new SolidColorBrush(Color.FromArgb(30, 99, 91, 255)),
            Margin = new Thickness(0, 0, 4, 0),
            Child = new TextBlock { Text = "↵", FontSize = 11, FontWeight = FontWeights.Bold, Foreground = (Brush)FindResource("AccentSolid"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        var copyMini = new Button
        {
            Content = "❐", ToolTip = "仅复制到剪贴板", Width = 22, Height = 22,
            Background = Brushes.Transparent, Foreground = (Brush)FindResource("InkSecondary"),
            BorderThickness = new Thickness(0), Cursor = Cursors.Hand, FontSize = 11.5
        };
        copyMini.Click += (_, e) => { e.Handled = true; CopyPhraseItem(item); };
        leftActions.Children.Add(pasteDot);
        leftActions.Children.Add(copyMini);
        Grid.SetColumn(leftActions, 0);
        rowGrid.Children.Add(leftActions);

        var center = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrWhiteSpace(item.Title))
        {
            center.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(24, 99, 91, 255)),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(7.5, 2, 7.5, 2),
                Margin = new Thickness(0, 0, 7, 0),
                Child = new TextBlock
                {
                    Text = item.Title.Trim(),
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (Brush)FindResource("AccentSolid")
                }
            });
        }
        center.Children.Add(new TextBlock
        {
            Text = item.SingleLinePreview,
            FontSize = 13,
            Foreground = (Brush)FindResource("InkPrimary"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 290
        });
        if (item.HasDynamicVariables)
        {
            center.Children.Add(new TextBlock
            {
                Text = " ✨",
                FontSize = 11,
                Foreground = (Brush)FindResource("AccentSolid"),
                ToolTip = "包含动态模板变量",
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        Grid.SetColumn(center, 1);
        rowGrid.Children.Add(center);

        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
        if (item.Shortcut is not null)
        {
            bool conflict = _hotkeys.PhraseStatuses.TryGetValue(item.Id, out var st) && st == HotkeyStatus.Conflict;
            right.Children.Add(new Border
            {
                Padding = new Thickness(6, 2, 6, 2),
                CornerRadius = new CornerRadius(5),
                Margin = new Thickness(0, 0, 5, 0),
                Background = conflict ? new SolidColorBrush(Color.FromArgb(30, 245, 158, 11)) : new SolidColorBrush(Color.FromArgb(16, 24, 27, 34)),
                BorderBrush = conflict ? new SolidColorBrush(Color.FromArgb(90, 245, 158, 11)) : (Brush)FindResource("GlassHairline"),
                BorderThickness = new Thickness(0.7),
                ToolTip = conflict ? "快捷键冲突，请右键编辑更换" : $"全局直填快捷键：{item.Shortcut.DisplayString}",
                Child = new TextBlock
                {
                    Text = item.Shortcut.DisplayString,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = conflict ? new SolidColorBrush(Color.FromRgb(217, 119, 6)) : (Brush)FindResource("InkSecondary")
                }
            });
        }
        var editMini = new Button
        {
            Content = "✎", ToolTip = "编辑短语 / 设置直填快捷键", Width = 22, Height = 22,
            Background = Brushes.Transparent, Foreground = (Brush)FindResource("InkTertiary"),
            BorderThickness = new Thickness(0), Cursor = Cursors.Hand, FontSize = 11.5
        };
        editMini.Click += (_, e) => { e.Handled = true; OpenPhraseEditor(item); };
        right.Children.Add(editMini);
        Grid.SetColumn(right, 2);
        rowGrid.Children.Add(right);

        var border = new Border
        {
            Margin = new Thickness(0, 2, 0, 2),
            Padding = new Thickness(9, 7, 9, 7),
            CornerRadius = new CornerRadius(12),
            Background = isSelected ? (Brush)FindResource("GlassSelectedBg") : Brushes.Transparent,
            BorderBrush = isSelected ? new SolidColorBrush(Color.FromArgb(95, 99, 91, 255)) : Brushes.Transparent,
            BorderThickness = new Thickness(0.9),
            Cursor = Cursors.Hand,
            Child = rowGrid
        };
        border.MouseEnter += (_, _) => { if (!isSelected) border.Background = (Brush)FindResource("GlassHoverBg"); };
        border.MouseLeave += (_, _) => { if (!isSelected) border.Background = Brushes.Transparent; };
        border.MouseLeftButtonUp += (_, _) =>
        {
            _selectedIndex = index;
            PastePhraseItem(item);
        };
        border.ContextMenu = BuildPhraseContextMenu(item);
        return border;
    }

    private ContextMenu BuildClipboardContextMenu(ClipboardItem item)
    {
        var menu = new ContextMenu();
        AddMenuItem(menu, "直接粘贴", () => PasteClipboardItem(item));
        AddMenuItem(menu, "仅复制", () => CopyClipboardItem(item));
        AddMenuItem(menu, "预览详情", () => OpenClipboardPreview(item));
        if (item.Kind is ClipboardItemKind.Text or ClipboardItemKind.Link)
        {
            menu.Items.Add(new Separator());
            AddMenuItem(menu, "存为快捷短语…", () => ShowNewPhraseModal(null, item.TextContent));
        }
        if (item.Kind == ClipboardItemKind.Image && _clipRepo.FullImagePath(item) is string imgPath && File.Exists(imgPath))
        {
            menu.Items.Add(new Separator());
            AddMenuItem(menu, "离线 OCR 识字", () => { OpenClipboardPreview(item); PreviewOcr_Click(this, new RoutedEventArgs()); });
            AddMenuItem(menu, "贴图到屏幕", () =>
            {
                var bytes = File.ReadAllBytes(imgPath);
                var bmp = new BitmapImage(new Uri(imgPath, UriKind.Absolute));
                HidePanel();
                _sound.Play(SnapSoundEffect.Pin);
                new PinImageWindow(bmp, bytes, _sound).Show();
            });
        }
        if (item.Kind == ClipboardItemKind.File && item.FilePaths.Count > 0 && File.Exists(item.FilePaths[0]))
        {
            AddMenuItem(menu, "在资源管理器中显示", () =>
            {
                try { Process.Start("explorer.exe", $"/select,\"{item.FilePaths[0]}\""); } catch { }
            });
        }
        menu.Items.Add(new Separator());
        AddMenuItem(menu, item.IsPinned ? "取消收藏" : "收藏置顶", () => _clipRepo.TogglePin(item.Id));
        AddMenuItem(menu, "删除记录", () => _clipRepo.DeleteItem(item.Id));
        return menu;
    }

    private ContextMenu BuildPhraseContextMenu(PhraseItem item)
    {
        var menu = new ContextMenu();
        AddMenuItem(menu, "直接填入", () => PastePhraseItem(item));
        AddMenuItem(menu, "仅复制", () => CopyPhraseItem(item));
        AddMenuItem(menu, "预览全文", () => OpenPhrasePreview(item));
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "编辑短语 / 设置直填快捷键…", () => OpenPhraseEditor(item));
        if (item.Shortcut is not null)
        {
            AddMenuItem(menu, "清除直填快捷键", () => _phraseRepo.UpdatePhraseShortcut(item.Id, null));
        }
        if (string.IsNullOrEmpty(SearchBox.Text))
        {
            AddMenuItem(menu, "上移一位", () => _phraseRepo.MovePhrase(item.Id, -1));
            AddMenuItem(menu, "下移一位", () => _phraseRepo.MovePhrase(item.Id, 1));
        }
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "删除短语", () => _phraseRepo.DeletePhrase(item.Id));
        return menu;
    }

    private static void AddMenuItem(ContextMenu menu, string header, Action onClick)
    {
        var mi = new MenuItem { Header = header };
        mi.Click += (_, _) => onClick();
        menu.Items.Add(mi);
    }

    // MARK: - Paste / Copy Actions

    private void PasteClipboardItem(ClipboardItem item)
    {
        Action dismiss = () => { if (!_isPinned) HidePanel(); };
        switch (item.Kind)
        {
            case ClipboardItemKind.Text:
            case ClipboardItemKind.Link:
                _paste.PasteText(item.TextContent, restoreAfter: false, waitForModifiersRelease: false, dismissPanel: dismiss);
                break;
            case ClipboardItemKind.Image:
                if (_clipRepo.FullImagePath(item) is string path && File.Exists(path))
                    _paste.PasteImageFile(path, dismiss);
                else
                    ShowInlineToast("原图文件不存在");
                break;
            case ClipboardItemKind.File:
                _paste.PasteFiles(item.FilePaths, dismiss);
                break;
        }
    }

    private void CopyClipboardItem(ClipboardItem item)
    {
        switch (item.Kind)
        {
            case ClipboardItemKind.Text:
            case ClipboardItemKind.Link:
                _paste.CopyText(item.TextContent, transient: true);
                break;
            case ClipboardItemKind.Image:
                if (_clipRepo.FullImagePath(item) is string path && File.Exists(path))
                    _paste.CopyImageFile(path, transient: true);
                break;
            case ClipboardItemKind.File:
                _paste.CopyFiles(item.FilePaths, transient: true);
                break;
        }
        _sound.Play(SnapSoundEffect.Copy);
        ShowInlineToast("已复制到剪贴板");
    }

    private void PastePhraseItem(PhraseItem item)
    {
        string? curClip = null;
        FocusPasteService.RunClipboardAction(() =>
        {
            if (Clipboard.ContainsText()) curClip = Clipboard.GetText();
        });
        var expanded = PhraseTemplateExpander.Expand(item.Content, curClip);
        bool restore = _settings.Current.RestoreClipboardAfterPhrasePaste;
        _paste.PasteText(expanded, restoreAfter: restore, waitForModifiersRelease: false, dismissPanel: () =>
        {
            if (!_isPinned) HidePanel();
        });
    }

    private void CopyPhraseItem(PhraseItem item)
    {
        string? curClip = null;
        FocusPasteService.RunClipboardAction(() =>
        {
            if (Clipboard.ContainsText()) curClip = Clipboard.GetText();
        });
        var expanded = PhraseTemplateExpander.Expand(item.Content, curClip);
        _paste.CopyText(expanded, transient: false);
        _sound.Play(SnapSoundEffect.Copy);
        ShowInlineToast("已复制短语");
    }

    // MARK: - Quick-Add Phrase (Zero Modal)

    private void QuickAddBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        bool hasText = !string.IsNullOrWhiteSpace(QuickAddBox.Text);
        QuickAddPlaceholder.Visibility = string.IsNullOrEmpty(QuickAddBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        BtnQuickSave.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        BtnQuickExpand.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        BtnQuickFromClipboard.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
    }

    private void QuickAddBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
            {
                QuickExpand_Click(sender, e);
            }
            else
            {
                SubmitQuickAdd();
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (!string.IsNullOrEmpty(QuickAddBox.Text))
                QuickAddBox.Text = string.Empty;
            else
                SearchBox.Focus();
            e.Handled = true;
        }
    }

    private void SubmitQuickAdd()
    {
        var raw = (QuickAddBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(raw)) return;
        QuickAddContent(raw);
        QuickAddBox.Text = string.Empty;
    }

    private void QuickFromClipboard_Click(object sender, RoutedEventArgs e)
    {
        string raw = string.Empty;
        FocusPasteService.RunClipboardAction(() =>
        {
            if (Clipboard.ContainsText()) raw = (Clipboard.GetText() ?? string.Empty).Trim();
        });
        if (string.IsNullOrEmpty(raw))
        {
            ShowInlineToast("当前剪贴板里没有可保存的文字");
            return;
        }
        QuickAddContent(raw);
    }

    private void QuickAddContent(string content)
    {
        EnsureValidGroup();
        var gid = _selectedGroupId ?? _phraseRepo.Groups[0].Id;
        var gName = _phraseRepo.GroupName(gid);

        var existing = _phraseRepo.Items.Where(i => i.GroupId == gid).ToList();
        int dupIdx = existing.FindIndex(i => i.Content.Trim() == content);
        if (dupIdx >= 0)
        {
            SearchBox.Text = string.Empty;
            _selectedIndex = dupIdx;
            RefreshAllUi();
            ShowInlineToast($"「{gName}」里已有这条短语");
            return;
        }

        if (_phraseRepo.AddPhrase(gid, string.Empty, content) is not null)
        {
            SearchBox.Text = string.Empty;
            var updated = _phraseRepo.FilteredItems(gid, string.Empty);
            _selectedIndex = Math.Max(0, updated.Count - 1);
            RefreshAllUi();
            ListScroller.ScrollToBottom();
            _sound.Play(SnapSoundEffect.Copy);
            ShowInlineToast($"已快速存入「{gName}」");
        }
    }

    // MARK: - Inline Phrase Editor Modal (with Per-Phrase Shortcut Recorder)

    private void OpenPhraseEditor(PhraseItem? existing, string? prefillTitle = null, string? prefillContent = null)
    {
        CloseAllModals();
        EnsureValidGroup();
        _editingPhrase = existing;
        _editorShortcut = existing?.Shortcut;

        EditorHeaderTitle.Text = existing is null ? "新建快捷短语" : "编辑快捷短语";
        EditorGroupCombo.ItemsSource = _phraseRepo.Groups.ToList();
        EditorGroupCombo.SelectedValue = existing?.GroupId ?? _selectedGroupId ?? _phraseRepo.Groups[0].Id;
        EditorTitleBox.Text = existing?.Title ?? prefillTitle ?? string.Empty;
        EditorContentBox.Text = existing?.Content ?? prefillContent ?? string.Empty;
        EditorDeleteBtn.Visibility = existing is null ? Visibility.Collapsed : Visibility.Visible;

        UpdateEditorShortcutUi();
        PhraseEditorOverlay.Visibility = Visibility.Visible;
        if (string.IsNullOrEmpty(EditorContentBox.Text)) EditorContentBox.Focus();
        else EditorTitleBox.Focus();
    }

    private void UpdateEditorShortcutUi()
    {
        if (_isRecordingEditorShortcut)
        {
            EditorShortcutBtn.Content = "按下快捷键…";
            EditorShortcutBtn.Background = (Brush)FindResource("AccentCapsuleBrush");
            EditorShortcutBtn.Foreground = Brushes.White;
            EditorShortcutClearBtn.Visibility = Visibility.Collapsed;
        }
        else
        {
            EditorShortcutBtn.Content = _editorShortcut?.DisplayString ?? "直填快捷键";
            EditorShortcutBtn.Background = new SolidColorBrush(Color.FromRgb(236, 238, 246));
            EditorShortcutBtn.Foreground = (Brush)FindResource("InkPrimary");
            EditorShortcutClearBtn.Visibility = _editorShortcut is not null ? Visibility.Visible : Visibility.Collapsed;
        }

        if (_editorShortcut is not null)
        {
            if (ShortcutSpec.IsReservedSystemShortcut(_editorShortcut))
            {
                EditorShortcutNotice.Text = "Ctrl+V/C/X/A/Z 或 Alt+F4 为系统保留键，请改用 Alt / Ctrl+Shift 等组合";
                EditorShortcutNotice.Visibility = Visibility.Visible;
                EditorSaveBtn.IsEnabled = false;
                return;
            }
            var conflict = _hotkeys.GlobalConflictKind(_editorShortcut);
            if (conflict is not null)
            {
                EditorShortcutNotice.Text = $"与核心快捷键「{ShortcutSpec.HotkeyTitle(conflict.Value)}」冲突，请换一组快捷键";
                EditorShortcutNotice.Visibility = Visibility.Visible;
                EditorSaveBtn.IsEnabled = false;
                return;
            }
            var dupOwner = _phraseRepo.PhraseUsingShortcut(_editorShortcut, _editingPhrase?.Id);
            if (dupOwner is not null)
            {
                EditorShortcutNotice.Text = $"保存后将自动把该快捷键从「{dupOwner.DisplayTitle}」转移到此短语";
                EditorShortcutNotice.Visibility = Visibility.Visible;
                EditorSaveBtn.IsEnabled = true;
                return;
            }
        }

        EditorShortcutNotice.Visibility = Visibility.Collapsed;
        EditorSaveBtn.IsEnabled = true;
    }

    private void EditorShortcutBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isRecordingEditorShortcut)
        {
            StopEditorShortcutRecordingIfActive();
            return;
        }
        _isRecordingEditorShortcut = true;
        UpdateEditorShortcutUi();
        _hotkeys.StartShortcutRecording(
            onRecorded: spec =>
            {
                _isRecordingEditorShortcut = false;
                if (spec is not null)
                {
                    _editorShortcut = spec;
                    _sound.Play(SnapSoundEffect.Copy);
                }
                UpdateEditorShortcutUi();
            },
            onLiveModifiers: mods =>
            {
                if (!_isRecordingEditorShortcut) return;
                var parts = new List<string>();
                if (mods.HasFlag(KeyModifiers.Control)) parts.Add("Ctrl");
                if (mods.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
                if (mods.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
                if (mods.HasFlag(KeyModifiers.Win)) parts.Add("Win");
                EditorShortcutBtn.Content = parts.Count > 0 ? string.Join("+", parts) + "+…" : "按下快捷键…";
            },
            onRejectedHint: hint =>
            {
                if (_isRecordingEditorShortcut) EditorShortcutBtn.Content = hint;
            });
    }

    private void StopEditorShortcutRecordingIfActive()
    {
        if (!_isRecordingEditorShortcut) return;
        _isRecordingEditorShortcut = false;
        _hotkeys.StopShortcutRecording();
        UpdateEditorShortcutUi();
    }

    private void EditorShortcutClear_Click(object sender, RoutedEventArgs e)
    {
        _editorShortcut = null;
        UpdateEditorShortcutUi();
    }

    private void EditorSave_Click(object sender, RoutedEventArgs e)
    {
        StopEditorShortcutRecordingIfActive();
        var content = EditorContentBox.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(content))
        {
            ShowInlineToast("请输入短语正文");
            return;
        }
        var gid = EditorGroupCombo.SelectedValue as string ?? _phraseRepo.Groups[0].Id;
        var title = EditorTitleBox.Text ?? string.Empty;

        if (_editingPhrase is not null)
        {
            _phraseRepo.UpdatePhrase(_editingPhrase.Id, gid, title, content, _editorShortcut);
            ShowInlineToast(_editorShortcut is not null ? $"已更新（{_editorShortcut.DisplayString} 直填）" : "已更新短语");
        }
        else
        {
            _phraseRepo.AddPhrase(gid, title, content, _editorShortcut);
            ShowInlineToast(_editorShortcut is not null ? $"已添加（{_editorShortcut.DisplayString} 直填）" : "已添加快捷短语");
        }
        CloseAllModals();
        RefreshAllUi();
    }

    private void EditorDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_editingPhrase is not null)
        {
            _phraseRepo.DeletePhrase(_editingPhrase.Id);
            ShowInlineToast("已删除短语");
        }
        CloseAllModals();
        RefreshAllUi();
    }

    // MARK: - Group Manager & Detail Preview Overlays

    private void OpenGroupManager_Click(object sender, RoutedEventArgs e)
    {
        CloseAllModals();
        RebuildGroupManagerList();
        GroupManagerOverlay.Visibility = Visibility.Visible;
        NewGroupNameBox.Focus();
    }

    private void RebuildGroupManagerList()
    {
        GroupsListPanel.Children.Clear();
        foreach (var g in _phraseRepo.Groups)
        {
            var captured = g;
            var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
            var del = new Button
            {
                Content = "删除", Padding = new Thickness(8, 3, 8, 3), FontSize = 11,
                Background = new SolidColorBrush(Color.FromArgb(24, 255, 59, 48)),
                Foreground = new SolidColorBrush(Color.FromRgb(217, 45, 32)),
                BorderThickness = new Thickness(0), Cursor = Cursors.Hand,
                IsEnabled = _phraseRepo.Groups.Count > 1
            };
            del.Click += (_, _) => { _phraseRepo.DeleteGroup(captured.Id); RebuildGroupManagerList(); RefreshAllUi(); };
            DockPanel.SetDock(del, Dock.Right);
            row.Children.Add(del);

            var count = _phraseRepo.Items.Count(i => i.GroupId == g.Id);
            row.Children.Add(new TextBlock
            {
                Text = $"{g.Name}  ({count} 条)",
                FontSize = 13,
                Foreground = (Brush)FindResource("InkPrimary"),
                VerticalAlignment = VerticalAlignment.Center
            });
            GroupsListPanel.Children.Add(row);
        }
    }

    private void AddGroup_Click(object sender, RoutedEventArgs e)
    {
        var name = (NewGroupNameBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(name)) return;
        _phraseRepo.AddGroup(name);
        NewGroupNameBox.Text = string.Empty;
        RebuildGroupManagerList();
        RefreshAllUi();
    }

    private void OpenClipboardPreview(ClipboardItem item)
    {
        CloseAllModals();
        _previewClip = item;
        _previewPhrase = null;
        PreviewTitleText.Text = item.Kind == ClipboardItemKind.Image ? $"图片预览（{item.ImageWidth}×{item.ImageHeight}）" : "剪贴板全文预览";

        if (item.Kind == ClipboardItemKind.Image && _clipRepo.FullImagePath(item) is string path && File.Exists(path))
        {
            PreviewTextContent.Visibility = Visibility.Collapsed;
            PreviewImageContent.Visibility = Visibility.Visible;
            PreviewImageContent.Source = new BitmapImage(new Uri(path, UriKind.Absolute));
            BtnPreviewOcr.Visibility = Visibility.Visible;
        }
        else
        {
            PreviewImageContent.Visibility = Visibility.Collapsed;
            PreviewTextContent.Visibility = Visibility.Visible;
            PreviewTextContent.Text = item.Kind == ClipboardItemKind.File ? string.Join(Environment.NewLine, item.FilePaths) : item.TextContent;
            BtnPreviewOcr.Visibility = Visibility.Collapsed;
        }
        DetailPreviewOverlay.Visibility = Visibility.Visible;
    }

    private void OpenPhrasePreview(PhraseItem item)
    {
        CloseAllModals();
        _previewClip = null;
        _previewPhrase = item;
        PreviewTitleText.Text = string.IsNullOrWhiteSpace(item.Title) ? "短语全文预览" : item.Title;
        PreviewImageContent.Visibility = Visibility.Collapsed;
        PreviewTextContent.Visibility = Visibility.Visible;
        PreviewTextContent.Text = item.Content;
        BtnPreviewOcr.Visibility = Visibility.Collapsed;
        DetailPreviewOverlay.Visibility = Visibility.Visible;
    }

    private async void PreviewOcr_Click(object sender, RoutedEventArgs e)
    {
        if (_previewClip is null || _clipRepo.FullImagePath(_previewClip) is not string path || !File.Exists(path)) return;
        PreviewImageContent.Visibility = Visibility.Collapsed;
        PreviewTextContent.Visibility = Visibility.Visible;
        PreviewTextContent.Text = "正在离线识别图片文字…";
        try
        {
            var text = await OcrService.RecognizeImageFileAsync(path);
            PreviewTextContent.Text = string.IsNullOrWhiteSpace(text) ? "未识别到文字" : text;
            _sound.Play(SnapSoundEffect.SaveOrOcr);
        }
        catch (Exception ex)
        {
            PreviewTextContent.Text = $"OCR 失败：{ex.Message}";
        }
    }

    private void PreviewCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_previewPhrase is not null) CopyPhraseItem(_previewPhrase);
        else if (_previewClip is not null)
        {
            if (PreviewTextContent.Visibility == Visibility.Visible && _previewClip.Kind == ClipboardItemKind.Image)
            {
                _paste.CopyText(PreviewTextContent.Text, transient: false);
                _sound.Play(SnapSoundEffect.Copy);
                ShowInlineToast("已复制识别文字");
            }
            else
            {
                CopyClipboardItem(_previewClip);
            }
        }
    }

    private void PreviewPaste_Click(object sender, RoutedEventArgs e)
    {
        var phrase = _previewPhrase;
        var clip = _previewClip;
        bool pastedOcrText = clip?.Kind == ClipboardItemKind.Image && PreviewTextContent.Visibility == Visibility.Visible;
        var ocrText = PreviewTextContent.Text;
        CloseAllModals();

        if (phrase is not null) PastePhraseItem(phrase);
        else if (pastedOcrText && !string.IsNullOrWhiteSpace(ocrText))
        {
            _paste.PasteText(ocrText, restoreAfter: false, waitForModifiersRelease: false, dismissPanel: () =>
            {
                if (!_isPinned) HidePanel();
            });
        }
        else if (clip is not null) PasteClipboardItem(clip);
    }

    // MARK: - Keyboard Navigation

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_isRecordingEditorShortcut) return;

        if (HasOpenModal)
        {
            if (e.Key == Key.Escape)
            {
                CloseAllModals();
                e.Handled = true;
            }
            else if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) != 0 && PhraseEditorOverlay.Visibility == Visibility.Visible)
            {
                EditorSave_Click(sender, e);
                e.Handled = true;
            }
            return;
        }

        if (QuickAddBox.IsKeyboardFocused)
        {
            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                SearchBox.Focus();
                e.Handled = true;
            }
            return;
        }

        var mods = Keyboard.Modifiers;
        bool emptySearch = string.IsNullOrEmpty(SearchBox.Text);

        switch (e.Key)
        {
            case Key.Escape:
                if (!emptySearch) SearchBox.Text = string.Empty;
                else HidePanel();
                e.Handled = true;
                return;

            case Key.Tab when mods == ModifierKeys.None:
                _activeTab = _activeTab == PanelTab.Clipboard ? PanelTab.Phrases : PanelTab.Clipboard;
                _selectedIndex = 0;
                RefreshAllUi();
                e.Handled = true;
                return;

            case Key.N when mods == ModifierKeys.Control && _activeTab == PanelTab.Phrases:
                QuickAddBox.Focus();
                e.Handled = true;
                return;

            case Key.N when mods == (ModifierKeys.Control | ModifierKeys.Shift) && _activeTab == PanelTab.Phrases:
                OpenPhraseEditor(null);
                e.Handled = true;
                return;

            case Key.F when mods == ModifierKeys.Control:
                SearchBox.Focus();
                e.Handled = true;
                return;

            case Key.Up:
                _selectedIndex = Math.Max(0, _selectedIndex - 1);
                RebuildItemRows();
                e.Handled = true;
                return;

            case Key.Down:
                _selectedIndex++;
                RebuildItemRows();
                e.Handled = true;
                return;

            case Key.Left when emptySearch && mods == ModifierKeys.None:
                SwitchCategory(-1);
                e.Handled = true;
                return;

            case Key.Right when emptySearch && mods == ModifierKeys.None:
                SwitchCategory(1);
                e.Handled = true;
                return;

            case Key.Enter when mods == ModifierKeys.None:
                PasteSelected();
                e.Handled = true;
                return;

            case Key.Space when emptySearch && mods == ModifierKeys.None:
                PreviewSelected();
                e.Handled = true;
                return;
        }
    }

    private void SwitchCategory(int delta)
    {
        if (_activeTab == PanelTab.Clipboard)
        {
            var all = Enum.GetValues<ClipboardFilter>();
            int idx = Array.IndexOf(all, _selectedFilter);
            _selectedFilter = all[(idx + delta + all.Length) % all.Length];
        }
        else if (_phraseRepo.Groups.Count > 1)
        {
            int idx = 0;
            for (int i = 0; i < _phraseRepo.Groups.Count; i++)
            {
                if (_phraseRepo.Groups[i].Id == _selectedGroupId) { idx = i; break; }
            }
            _selectedGroupId = _phraseRepo.Groups[(idx + delta + _phraseRepo.Groups.Count) % _phraseRepo.Groups.Count].Id;
        }
        _selectedIndex = 0;
        RefreshAllUi();
    }

    private void PasteSelected()
    {
        var q = SearchBox.Text ?? string.Empty;
        if (_activeTab == PanelTab.Clipboard)
        {
            var items = _clipRepo.FilteredItems(_selectedFilter, q);
            if (_selectedIndex >= 0 && _selectedIndex < items.Count) PasteClipboardItem(items[_selectedIndex]);
        }
        else
        {
            var items = _phraseRepo.FilteredItems(_selectedGroupId, q);
            if (_selectedIndex >= 0 && _selectedIndex < items.Count) PastePhraseItem(items[_selectedIndex]);
        }
    }

    private void PreviewSelected()
    {
        var q = SearchBox.Text ?? string.Empty;
        if (_activeTab == PanelTab.Clipboard)
        {
            var items = _clipRepo.FilteredItems(_selectedFilter, q);
            if (_selectedIndex >= 0 && _selectedIndex < items.Count) OpenClipboardPreview(items[_selectedIndex]);
        }
        else
        {
            var items = _phraseRepo.FilteredItems(_selectedGroupId, q);
            if (_selectedIndex >= 0 && _selectedIndex < items.Count) OpenPhrasePreview(items[_selectedIndex]);
        }
    }

    private void CloseAllModals()
    {
        StopEditorShortcutRecordingIfActive();
        PhraseEditorOverlay.Visibility = Visibility.Collapsed;
        GroupManagerOverlay.Visibility = Visibility.Collapsed;
        DetailPreviewOverlay.Visibility = Visibility.Collapsed;
    }

    private void EnsureValidGroup()
    {
        _phraseRepo.EnsureDefaultGroupIfNeeded();
        if (string.IsNullOrEmpty(_selectedGroupId) || !_phraseRepo.Groups.Any(g => g.Id == _selectedGroupId))
        {
            _selectedGroupId = _phraseRepo.Groups[0].Id;
        }
    }

    private string CurrentGroupName()
    {
        EnsureValidGroup();
        return _phraseRepo.GroupName(_selectedGroupId ?? _phraseRepo.Groups[0].Id);
    }

    private void ShowInlineToast(string msg)
    {
        InlineToastText.Text = msg;
        InlineToast.Visibility = Visibility.Visible;
        _toastTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.8) };
        _toastTimer.Stop();
        _toastTimer.Tick -= OnToastTick;
        _toastTimer.Tick += OnToastTick;
        _toastTimer.Start();
    }

    private void OnToastTick(object? sender, EventArgs e)
    {
        _toastTimer?.Stop();
        InlineToast.Visibility = Visibility.Collapsed;
    }

    private static Color TryParseColor(string hex, Color fallback)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex); } catch { return fallback; }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) { try { DragMove(); } catch { } }
    }
    private void TabClipboard_Click(object sender, RoutedEventArgs e) { _activeTab = PanelTab.Clipboard; _selectedIndex = 0; RefreshAllUi(); }
    private void TabPhrases_Click(object sender, RoutedEventArgs e) { _activeTab = PanelTab.Phrases; _selectedIndex = 0; RefreshAllUi(); }
    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        ClearSearchBtn.Visibility = string.IsNullOrEmpty(SearchBox.Text) ? Visibility.Collapsed : Visibility.Visible;
        _selectedIndex = 0;
        RefreshAllUi();
    }
    private void ClearSearch_Click(object sender, RoutedEventArgs e) => SearchBox.Text = string.Empty;
    private void HeaderScreenshot_Click(object sender, RoutedEventArgs e) { HidePanel(); _onStartScreenshot(); }
    private void HeaderRecord_Click(object sender, RoutedEventArgs e) { HidePanel(); _onStartRecording(); }
    private void HeaderPin_Click(object sender, RoutedEventArgs e) { _isPinned = !_isPinned; UpdateHeaderTooltips(); }
    private void HeaderSettings_Click(object sender, RoutedEventArgs e) => _onOpenSettings();
    private void ClearUnpinnedClipboard_Click(object sender, RoutedEventArgs e) { _clipRepo.ClearUnpinnedHistory(); ShowInlineToast("已清空非收藏历史"); }
    private void OpenFullNewPhrase_Click(object sender, RoutedEventArgs e)
    {
        var draft = (QuickAddBox.Text ?? string.Empty).Trim();
        QuickAddBox.Text = string.Empty;
        OpenPhraseEditor(null, null, string.IsNullOrEmpty(draft) ? null : draft);
    }
    private void QuickSave_Click(object sender, RoutedEventArgs e) => SubmitQuickAdd();
    private void QuickExpand_Click(object sender, RoutedEventArgs e) => OpenFullNewPhrase_Click(sender, e);
    private void EmptySearchQuickSave_Click(object sender, RoutedEventArgs e)
    {
        var raw = (SearchBox.Text ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(raw)) QuickAddContent(raw);
    }
    private void CloseEditorOverlay_Click(object sender, RoutedEventArgs e) => CloseAllModals();
    private void CloseGroupManager_Click(object sender, RoutedEventArgs e) => CloseAllModals();
    private void ClosePreviewOverlay_Click(object sender, RoutedEventArgs e) => CloseAllModals();
    private void InsertVarClipboard_Click(object sender, RoutedEventArgs e) => EditorContentBox.AppendText("{clipboard}");
    private void InsertVarDate_Click(object sender, RoutedEventArgs e) => EditorContentBox.AppendText("{date}");
    private void InsertVarTime_Click(object sender, RoutedEventArgs e) => EditorContentBox.AppendText("{time}");
}
