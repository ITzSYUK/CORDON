using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using StalkerModLauncher.Models;
using StalkerModLauncher.Resources;
using StalkerModLauncher.Themes;
using StalkerModLauncher.ViewModels;
using StalkerModLauncher.Views;

namespace StalkerModLauncher.Views.Controls;

public partial class ModPanelView : UserControl
{
    private static readonly DependencyProperty ScrollProfileProperty = DependencyProperty.Register(
        "ScrollProfile", typeof(ModProfile), typeof(ModPanelView),
        new PropertyMetadata(null, (view, _) => ((ModPanelView)view).ResetModScroll()));

    public static readonly DependencyProperty ShowStandaloneToggleProperty = DependencyProperty.Register(
        nameof(ShowStandaloneToggle),
        typeof(bool),
        typeof(ModPanelView),
        new PropertyMetadata(true));

    public static readonly DependencyProperty UseCompactHeaderProperty = DependencyProperty.Register(
        nameof(UseCompactHeader),
        typeof(bool),
        typeof(ModPanelView),
        new PropertyMetadata(false));

    public static readonly DependencyProperty UseDockedHeaderProperty = DependencyProperty.Register(
        nameof(UseDockedHeader),
        typeof(bool),
        typeof(ModPanelView),
        new PropertyMetadata(false));

    public static readonly DependencyProperty UsePdaThemeProperty = DependencyProperty.Register(
        nameof(UsePdaTheme),
        typeof(bool),
        typeof(ModPanelView),
        new PropertyMetadata(false, OnUsePdaThemeChanged));

    public static readonly DependencyProperty ShowHeadingTextProperty = DependencyProperty.Register(
        nameof(ShowHeadingText),
        typeof(bool),
        typeof(ModPanelView),
        new PropertyMetadata(true));

    private sealed record ModDragPayload(IReadOnlyList<ModEntry> Mods);
    private sealed record GroupDragPayload(string GroupName);

    private Point _dragStartPoint;
    private ModEntry? _draggedMod;
    private ModEntry? _pendingGroupHeaderMod;
    private ListViewItem? _dropTargetItem;
    private Border? _dropTargetGroupHeader;
    private bool _dropAfter;
    private bool _dropHeaderTop;
    private bool _dropAtListEnd;
    private bool _preserveSelectionForPotentialDrag;
    private bool _dragInProgress;
    private ResourceDictionary? _pdaTheme;
    private Window? _hostWindow;
    private Action<string>? _completeGroupNamePrompt;

    public ModPanelView()
    {
        InitializeComponent();
        SetBinding(ScrollProfileProperty, nameof(MainViewModel.SelectedProfile));
        Loaded += ModPanelView_OnLoaded;
        Unloaded += ModPanelView_OnUnloaded;
        ApplyColumnHeaderStyle();
    }

    private void ModPanelView_OnLoaded(object sender, RoutedEventArgs e)
    {
        ApplyColumnHeaderStyle();
        AttachHostWindowKeyHandler();
    }

    private void ModPanelView_OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachHostWindowKeyHandler();
    }

    private void AttachHostWindowKeyHandler()
    {
        var window = Window.GetWindow(this);
        if (ReferenceEquals(window, _hostWindow))
        {
            return;
        }

        DetachHostWindowKeyHandler();
        _hostWindow = window;
        if (_hostWindow is not null)
        {
            _hostWindow.PreviewKeyDown += HostWindow_OnPreviewKeyDown;
        }
    }

    private void DetachHostWindowKeyHandler()
    {
        if (_hostWindow is not null)
        {
            _hostWindow.PreviewKeyDown -= HostWindow_OnPreviewKeyDown;
            _hostWindow = null;
        }
    }

    private void HostWindow_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled || !IsVisible || !IsEnabled || !ModSearchBox.IsVisible)
        {
            return;
        }

        if (e.OriginalSource is DependencyObject source &&
            !IsDescendantOf(source, this) &&
            FindAncestor<TextBox>(source) is not null)
        {
            return;
        }

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (HandlePanelKeyDown(key, Keyboard.Modifiers))
        {
            e.Handled = true;
        }
    }

    private void ResetModScroll()
    {
        _ = Dispatcher.InvokeAsync(
            () => FindVisualChild<ScrollViewer>(ModsList)?.ScrollToTop(),
            DispatcherPriority.Loaded);
    }

    public bool ShowStandaloneToggle
    {
        get => (bool)GetValue(ShowStandaloneToggleProperty);
        set => SetValue(ShowStandaloneToggleProperty, value);
    }

    public bool UseCompactHeader
    {
        get => (bool)GetValue(UseCompactHeaderProperty);
        set => SetValue(UseCompactHeaderProperty, value);
    }

    public bool UseDockedHeader
    {
        get => (bool)GetValue(UseDockedHeaderProperty);
        set => SetValue(UseDockedHeaderProperty, value);
    }

    public bool UsePdaTheme
    {
        get => (bool)GetValue(UsePdaThemeProperty);
        set => SetValue(UsePdaThemeProperty, value);
    }

    public bool ShowHeadingText
    {
        get => (bool)GetValue(ShowHeadingTextProperty);
        set => SetValue(ShowHeadingTextProperty, value);
    }

    private static void OnUsePdaThemeChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs e)
    {
        ((ModPanelView)dependencyObject).UpdatePdaTheme((bool)e.NewValue);
    }

    private void UpdatePdaTheme(bool enabled)
    {
        if (enabled && _pdaTheme is null)
        {
            _pdaTheme = new ResourceDictionary
            {
                Source = PdaThemeSelector.CurrentSource
            };
            Resources.MergedDictionaries.Add(_pdaTheme);
        }
        else if (!enabled && _pdaTheme is not null)
        {
            Resources.MergedDictionaries.Remove(_pdaTheme);
            _pdaTheme = null;
        }

        ApplyColumnHeaderStyle();
    }

    private void ApplyColumnHeaderStyle()
    {
        if (UsePdaTheme)
        {
            ModSearchBox.ClearValue(StyleProperty);
            ModSearchBox.Padding = new Thickness(8, 5, 76, 5);
            ModConflictsButton.ClearValue(StyleProperty);
            ApplyGridViewColumnHeaderStyles(
                "PdaGridViewColumnHeaderStyle",
                "PdaGridViewColumnHeaderLeftStyle",
                "PdaGridViewColumnHeaderLastLeftStyle");

            return;
        }

        ModSearchBox.ClearValue(Control.PaddingProperty);
        if (TryFindResource("ClassicTextBoxStyle") is Style classicSearchStyle)
        {
            ModSearchBox.Style = classicSearchStyle;
        }

        if (TryFindResource("ClassicModConflictsButtonStyle") is Style classicConflictsStyle)
        {
            ModConflictsButton.Style = classicConflictsStyle;
        }

        ApplyGridViewColumnHeaderStyles(
            "ClassicGridViewColumnHeaderStyle",
            "ClassicGridViewColumnHeaderLeftStyle",
            "ClassicGridViewColumnHeaderLastLeftStyle");
    }

    private void ApplyGridViewColumnHeaderStyles(
        string baseStyleKey,
        string leftStyleKey,
        string lastLeftStyleKey)
    {
        if (TryFindResource(baseStyleKey) is Style headerStyle)
        {
            ModsGridView.ColumnHeaderContainerStyle = headerStyle;
        }
        else
        {
            ModsGridView.ClearValue(GridView.ColumnHeaderContainerStyleProperty);
        }

        if (ModsGridView.Columns.Count >= 4)
        {
            if (TryFindResource(leftStyleKey) is Style leftStyle)
            {
                ModsGridView.Columns[2].HeaderContainerStyle = leftStyle;
            }
            else
            {
                ModsGridView.Columns[2].ClearValue(GridViewColumn.HeaderContainerStyleProperty);
            }

            if (TryFindResource(lastLeftStyleKey) is Style lastLeftStyle)
            {
                ModsGridView.Columns[3].HeaderContainerStyle = lastLeftStyle;
            }
            else
            {
                ModsGridView.Columns[3].ClearValue(GridViewColumn.HeaderContainerStyleProperty);
            }
        }
    }

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    private void ModsList_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _draggedMod = null;
        _pendingGroupHeaderMod = null;
        if (e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        var groupHeader = FindAncestor<Border>(source, "ModGroupHeader");
        if (groupHeader?.DataContext is ModEntry { ShowsGroupHeader: true } groupMod)
        {
            _pendingGroupHeaderMod = groupMod;
            _dragStartPoint = e.GetPosition(ModsList);
            e.Handled = true;
            return;
        }

        if (IsInteractiveDragSource(source))
        {
            return;
        }

        var item = FindAncestor<ListViewItem>(source);
        _draggedMod = item?.DataContext as ModEntry;
        _dragStartPoint = e.GetPosition(ModsList);

        // WPF normally collapses an extended selection as soon as an already
        // selected row is pressed. Keep it intact long enough to start a group drag.
        _preserveSelectionForPotentialDrag = item is { IsSelected: true } &&
                                             ModsList.SelectedItems.Count > 1 &&
                                             Keyboard.Modifiers == ModifierKeys.None;
        if (_preserveSelectionForPotentialDrag)
        {
            item!.Focus();
            e.Handled = true;
        }
    }

    private void ModsList_OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_pendingGroupHeaderMod is { } headerMod)
        {
            var wasDragging = _dragInProgress;
            _pendingGroupHeaderMod = null;
            var releaseHeader = e.OriginalSource is DependencyObject source
                ? FindAncestor<Border>(source, "ModGroupHeader")
                : null;
            if (!wasDragging &&
                !IsModListFiltered() &&
                ReferenceEquals(releaseHeader?.DataContext, headerMod))
            {
                ViewModel?.SetModGroupCollapsed(headerMod.GroupName, !headerMod.IsGroupCollapsed);
                ClearCollapsedSelections();
            }

            e.Handled = true;
            return;
        }

        if (_preserveSelectionForPotentialDrag && !_dragInProgress && _draggedMod is not null)
        {
            var clickedMod = _draggedMod;
            ModsList.SelectedItems.Clear();
            ModsList.SelectedItem = clickedMod;
        }

        _preserveSelectionForPotentialDrag = false;
        _draggedMod = null;
    }

    private void ModsList_OnPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        var groupHeader = FindAncestor<Border>(source, "ModGroupHeader");
        if (groupHeader?.DataContext is ModEntry { ShowsGroupHeader: true })
        {
            ModGroupHeader_OnPreviewMouseRightButtonDown(groupHeader, e);
            return;
        }

        var item = FindAncestor<ListViewItem>(source);
        if (item?.DataContext is not ModEntry mod)
        {
            return;
        }

        if (!ModsList.SelectedItems.Contains(mod))
        {
            ModsList.SelectedItem = mod;
        }

        var selectedMods = GetSelectedModsInProfileOrder();
        var canEdit = ViewModel?.CanEditSelectedProfile == true;
        var groupName = selectedMods.FirstOrDefault()?.GroupName ?? string.Empty;
        var canMoveWithinGroup = canEdit && groupName.Length > 0 &&
            selectedMods.All(selected => selected.GroupName.Equals(groupName, StringComparison.OrdinalIgnoreCase));
        var contextMenu = new ContextMenu();
        contextMenu.Items.Add(CreateLeftClickMenuItem(
            Strings.Conflict_Details,
            ViewModel?.ShowSelectedModConflictsCommand.CanExecute(mod) == true,
            () =>
            {
                ViewModel?.ShowSelectedModConflictsCommand.Execute(mod);
                contextMenu.IsOpen = false;
            }));
        contextMenu.Items.Add(CreateLeftClickMenuItem(
            Strings.Mod_EditInNewWindow,
            ViewModel is not null,
            () => OpenModListWindow(contextMenu)));
        contextMenu.Items.Add(new Separator());
        var canEnableSelected = canEdit && selectedMods.Any(mod => !mod.IsEnabled);
        var canDisableSelected = canEdit && selectedMods.Any(mod => mod.IsEnabled);
        contextMenu.Items.Add(CreateLeftClickMenuItem(
            Strings.Mod_EnableSelected,
            canEnableSelected,
            () =>
            {
                ViewModel?.SetSelectedModsEnabled(selectedMods, enabled: true);
                contextMenu.IsOpen = false;
            }));
        contextMenu.Items.Add(CreateLeftClickMenuItem(
            Strings.Mod_DisableSelected,
            canDisableSelected,
            () =>
            {
                ViewModel?.SetSelectedModsEnabled(selectedMods, enabled: false);
                contextMenu.IsOpen = false;
            }));
        contextMenu.Items.Add(CreateLeftClickMenuItem(
            Strings.Mod_CreateGroup,
            canEdit,
            () => CreateModGroup(selectedMods, contextMenu)));
        AddMoveToGroupItems(contextMenu, selectedMods, canEdit);
        contextMenu.Items.Add(new Separator());
        contextMenu.Items.Add(CreateLeftClickMenuItem(
            Strings.Mod_MoveToGroupStart,
            canMoveWithinGroup,
            () => MoveSelectedModsWithinGroup(selectedMods, moveToEnd: false, contextMenu)));
        contextMenu.Items.Add(CreateLeftClickMenuItem(
            Strings.Mod_MoveToGroupEnd,
            canMoveWithinGroup,
            () => MoveSelectedModsWithinGroup(selectedMods, moveToEnd: true, contextMenu)));
        contextMenu.Items.Add(new Separator());
        contextMenu.Items.Add(CreateLeftClickMenuItem(
            Strings.Common_MoveFirst,
            canEdit,
            () => MoveSelectedMods(selectedMods, moveToEnd: false, contextMenu)));
        contextMenu.Items.Add(CreateLeftClickMenuItem(
            Strings.Common_MoveLast,
            canEdit,
            () => MoveSelectedMods(selectedMods, moveToEnd: true, contextMenu)));
        contextMenu.Items.Add(CreateLeftClickMenuItem(
            Strings.Common_Remove,
            canEdit,
            () =>
            {
                ViewModel?.RemoveMods(selectedMods);
                contextMenu.IsOpen = false;
            }));
        contextMenu.PlacementTarget = item;
        contextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        contextMenu.IsOpen = true;
        e.Handled = true;
    }

    private void ModsList_OnMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source ||
            IsInteractiveDragSource(source) ||
            FindAncestor<Border>(source, "ModGroupHeader") is not null)
        {
            return;
        }

        var mod = FindAncestor<ListViewItem>(source)?.DataContext as ModEntry;
        if (mod is not null && ViewModel?.ShowSelectedModConflictsCommand.CanExecute(mod) == true)
        {
            ViewModel.ShowSelectedModConflictsCommand.Execute(mod);
            e.Handled = true;
        }
    }

    private void ModSearchBox_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (UsePdaTheme &&
            e.Key == Key.Escape &&
            Keyboard.Modifiers == ModifierKeys.None &&
            !string.IsNullOrEmpty(ModSearchBox.Text))
        {
            ClearModSearch();
            e.Handled = true;
        }
    }

    private void ClearModSearchButton_OnClick(object sender, RoutedEventArgs e)
    {
        ClearModSearch();
        ModSearchBox.Focus();
    }

    private void ClearModSearch()
    {
        if (ViewModel is not null)
        {
            ViewModel.ModSearchText = string.Empty;
        }
        else
        {
            ModSearchBox.Clear();
        }
    }

    private void ModPanel_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (HandlePanelKeyDown(key, Keyboard.Modifiers))
        {
            e.Handled = true;
        }
    }

    internal bool HandlePanelKeyDown(Key key, ModifierKeys modifiers)
    {
        if (GroupNamePromptPanel.Visibility == Visibility.Visible)
        {
            return false;
        }

        if (modifiers == ModifierKeys.Control && key == Key.F)
        {
            ModSearchBox.Focus();
            ModSearchBox.SelectAll();
            return true;
        }

        return false;
    }

    private void ModsList_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (HandleModListKeyDown(key, Keyboard.Modifiers, e.OriginalSource as DependencyObject, e.IsRepeat))
        {
            e.Handled = true;
        }
    }

    internal bool HandleModListKeyDown(
        Key key,
        ModifierKeys modifiers,
        DependencyObject? originalSource,
        bool isRepeat = false)
    {
        if (ViewModel is null ||
            GroupNamePromptPanel.Visibility == Visibility.Visible ||
            (originalSource is not null && FindAncestor<TextBox>(originalSource) is not null))
        {
            return false;
        }

        if (modifiers == ModifierKeys.None && key == Key.Space)
        {
            if (originalSource is not null &&
                FindAncestor<System.Windows.Controls.Primitives.ButtonBase>(originalSource) is not null)
            {
                return false;
            }

            if (!ViewModel.CanEditSelectedProfile)
            {
                return false;
            }

            var selectedMods = GetSelectedModsInProfileOrder();
            if (selectedMods.Count == 0)
            {
                return false;
            }

            if (isRepeat)
            {
                return true;
            }

            var shouldEnable = selectedMods.Any(mod => !mod.IsEnabled);
            ViewModel.SetSelectedModsEnabled(selectedMods, shouldEnable);
            return true;
        }

        if (modifiers == ModifierKeys.None && key == Key.Delete)
        {
            if (!ViewModel.CanEditSelectedProfile)
            {
                return false;
            }

            var selectedMods = GetSelectedModsInProfileOrder();
            if (selectedMods.Count == 0)
            {
                return false;
            }

            ViewModel.RemoveMods(selectedMods);
            return true;
        }

        if (modifiers == ModifierKeys.Alt && key is Key.Up or Key.Down)
        {
            if (!ViewModel.CanEditSelectedProfile)
            {
                return false;
            }

            var selectedMods = GetSelectedModsInProfileOrder();
            if (selectedMods.Count == 0)
            {
                return false;
            }

            var direction = key == Key.Up ? -1 : 1;
            if (ViewModel.MoveModsByStep(selectedMods, direction))
            {
                var focusTarget = direction < 0 ? selectedMods[0] : selectedMods[^1];
                RestoreSelection(selectedMods, scrollIntoView: true, scrollTarget: focusTarget);
                ModsList.UpdateLayout();
                if (ModsList.ItemContainerGenerator.ContainerFromItem(focusTarget) is ListViewItem container)
                {
                    container.Focus();
                }
            }

            return true;
        }

        return false;
    }

    private void ModsList_OnMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _pendingGroupHeaderMod = null;
            return;
        }

        var currentPosition = e.GetPosition(ModsList);
        if (ViewModel?.CanEditSelectedProfile != true ||
            (_draggedMod is null && _pendingGroupHeaderMod is null) ||
            (Math.Abs(currentPosition.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
             Math.Abs(currentPosition.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance))
        {
            return;
        }

        if (_pendingGroupHeaderMod is { } headerMod)
        {
            _pendingGroupHeaderMod = null;
            try
            {
                _dragInProgress = true;
                DragDrop.DoDragDrop(
                    ModsList,
                    new GroupDragPayload(headerMod.GroupName),
                    DragDropEffects.Move);
            }
            finally
            {
                _dragInProgress = false;
                _pendingGroupHeaderMod = null;
                _draggedMod = null;
                ClearDropHighlight();
            }

            return;
        }

        var draggedMods = ModsList.SelectedItems.Contains(_draggedMod)
            ? GetSelectedModsInProfileOrder()
            : [_draggedMod!];
        if (draggedMods.Count == 0)
        {
            return;
        }

        try
        {
            _dragInProgress = true;
            DragDrop.DoDragDrop(
                ModsList,
                new ModDragPayload(draggedMods),
                DragDropEffects.Move);
        }
        finally
        {
            _dragInProgress = false;
            _preserveSelectionForPotentialDrag = false;
            _draggedMod = null;
            ClearDropHighlight();
        }
    }

    private void ModsList_OnDragOver(object sender, DragEventArgs e)
    {
        if (ViewModel?.CanEditSelectedProfile != true)
        {
            ClearDropHighlight();
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            ClearDropHighlight();
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
            AutoScroll(e);
            return;
        }

        var isModDrag = e.Data.GetDataPresent(typeof(ModDragPayload));
        var isGroupDrag = !isModDrag && e.Data.GetDataPresent(typeof(GroupDragPayload));
        if (!isModDrag && !isGroupDrag)
        {
            e.Effects = DragDropEffects.None;
            return;
        }

        e.Handled = true;
        AutoScroll(e);

        ListViewItem? target;
        Border? groupHeader;
        bool dropAfter;
        var dropHeaderTop = false;
        bool dropAtListEnd;
        var valid = isModDrag
            ? TryGetModDropTarget(e, out target, out groupHeader, out dropAfter, out dropAtListEnd)
            : TryGetGroupDropTarget(
                e,
                (GroupDragPayload)e.Data.GetData(typeof(GroupDragPayload))!,
                out target,
                out groupHeader,
                out dropAfter,
                out dropHeaderTop,
                out dropAtListEnd);
        if (!valid)
        {
            ClearDropHighlight();
            e.Effects = DragDropEffects.None;
            return;
        }

        e.Effects = DragDropEffects.Move;
        if (target == _dropTargetItem &&
            groupHeader == _dropTargetGroupHeader &&
            dropAfter == _dropAfter &&
            dropHeaderTop == _dropHeaderTop &&
            dropAtListEnd == _dropAtListEnd)
        {
            return;
        }

        ClearDropHighlight();
        _dropTargetItem = target;
        _dropTargetGroupHeader = groupHeader;
        _dropAfter = dropAfter;
        _dropHeaderTop = dropHeaderTop;
        _dropAtListEnd = dropAtListEnd;
        SetDropHighlight(_dropTargetItem, _dropTargetGroupHeader, dropAfter, dropHeaderTop, dropAtListEnd);
    }

    private bool TryGetModDropTarget(
        DragEventArgs e,
        out ListViewItem? target,
        out Border? groupHeader,
        out bool dropAfter,
        out bool dropAtListEnd)
    {
        target = null;
        groupHeader = null;
        dropAfter = false;
        dropAtListEnd = false;
        if (e.OriginalSource is DependencyObject source)
        {
            if (IsNonDropChrome(source))
            {
                return false;
            }

            target = FindAncestor<ListViewItem>(source);
        }

        if (target is null)
        {
            if (!CanDropAtListEnd(e))
            {
                return false;
            }

            dropAtListEnd = true;
            return true;
        }

        var body = target.Template.FindName("ModBody", target) as FrameworkElement ?? target;
        dropAfter = e.GetPosition(body).Y > body.ActualHeight / 2;
        if (target.DataContext is ModEntry { ShowsGroupHeader: true } mod &&
            target.Template.FindName("ModGroupHeader", target) is Border header)
        {
            var y = e.GetPosition(header).Y;
            if (y <= header.ActualHeight / 2)
            {
                return false;
            }

            if (!dropAfter || mod.IsGroupCollapsed)
            {
                target = null;
                groupHeader = header;
                dropAfter = false;
                return true;
            }
        }

        return true;
    }

    private bool TryGetGroupDropTarget(
        DragEventArgs e,
        GroupDragPayload payload,
        out ListViewItem? target,
        out Border? groupHeader,
        out bool dropAfter,
        out bool dropHeaderTop,
        out bool dropAtListEnd)
    {
        target = null;
        groupHeader = null;
        dropAfter = false;
        dropHeaderTop = false;
        dropAtListEnd = false;
        if (e.OriginalSource is DependencyObject source)
        {
            if (IsNonDropChrome(source))
            {
                return false;
            }

            target = FindAncestor<ListViewItem>(source);
        }

        if (target is null)
        {
            if (!CanDropAtListEnd(e))
            {
                return false;
            }

            dropAtListEnd = true;
            return true;
        }

        if (target.DataContext is not ModEntry targetMod ||
            targetMod.GroupName.Equals(payload.GroupName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!targetMod.ViewGroupKey.IsGroup)
        {
            var body = target.Template.FindName("ModBody", target) as FrameworkElement ?? target;
            dropAfter = e.GetPosition(body).Y > body.ActualHeight / 2;
            return true;
        }

        if (targetMod.ShowsGroupHeader &&
            target.Template.FindName("ModGroupHeader", target) is Border header)
        {
            var headerY = e.GetPosition(header).Y;
            if (targetMod.IsGroupCollapsed)
            {
                target = null;
                groupHeader = header;
                dropAfter = headerY > header.ActualHeight / 2;
                dropHeaderTop = !dropAfter;
                return true;
            }

            if (headerY <= header.ActualHeight)
            {
                target = null;
                groupHeader = header;
                dropAfter = false;
                dropHeaderTop = true;
                return true;
            }
        }

        if (IsLastVisibleModInGroup(target))
        {
            var body = target.Template.FindName("ModBody", target) as FrameworkElement ?? target;
            if (e.GetPosition(body).Y > body.ActualHeight / 2)
            {
                dropAfter = true;
                return true;
            }
        }

        return false;
    }

    private bool IsLastVisibleModInGroup(ListViewItem item)
    {
        if (item.DataContext is not ModEntry { ViewGroupKey.IsGroup: true } mod)
        {
            return false;
        }

        var index = ModsList.ItemContainerGenerator.IndexFromContainer(item);
        return index >= 0 && (index + 1 >= ModsList.Items.Count ||
                              ModsList.Items[index + 1] is not ModEntry next ||
                              next.ViewGroupKey != mod.ViewGroupKey);
    }

    private bool CanDropAtListEnd(DragEventArgs e)
    {
        if (ModsList.Items.Count == 0)
        {
            return false;
        }

        var cursorY = e.GetPosition(ModsList).Y;
        if (cursorY < 0 || cursorY > ModsList.ActualHeight)
        {
            return false;
        }

        for (var index = ModsList.Items.Count - 1; index >= 0; index--)
        {
            if (ModsList.ItemContainerGenerator.ContainerFromIndex(index) is FrameworkElement lastContainer &&
                lastContainer.ActualHeight > 0)
            {
                var bottom = lastContainer.TranslatePoint(new Point(0, lastContainer.ActualHeight), ModsList).Y;
                return cursorY >= bottom - 2;
            }
        }

        return true;
    }

    private static bool IsNonDropChrome(DependencyObject source)
    {
        return FindAncestor<GridViewColumnHeader>(source) is not null ||
               FindAncestor<GridViewHeaderRowPresenter>(source) is not null ||
               FindAncestor<System.Windows.Controls.Primitives.ScrollBar>(source) is not null;
    }

    private bool IsBeforeModGroupHeader(ListViewItem item)
    {
        var index = ModsList.ItemContainerGenerator.IndexFromContainer(item);
        return index >= 0 && index + 1 < ModsList.Items.Count &&
               ModsList.Items[index + 1] is ModEntry { ShowsGroupHeader: true };
    }

    private void ModsList_OnDragLeave(object sender, DragEventArgs e)
    {
        ClearDropHighlight();
    }

    private void ModsList_OnDrop(object sender, DragEventArgs e)
    {
        if (ViewModel?.CanEditSelectedProfile != true)
        {
            ClearDropHighlight();
            return;
        }

        if (e.Data.GetDataPresent(typeof(ModDragPayload)))
        {
            e.Handled = true;
            if (!TryGetModDropTarget(e, out var targetItem, out var groupHeader, out var dropAfter, out var dropAtListEnd))
            {
                ClearDropHighlight();
                e.Effects = DragDropEffects.None;
                return;
            }

            var payload = (ModDragPayload)e.Data.GetData(typeof(ModDragPayload))!;
            var groupHeaderMod = groupHeader?.DataContext as ModEntry;
            var target = targetItem?.DataContext as ModEntry;
            var mods = ViewModel.SelectedProfile?.Mods;
            if (groupHeaderMod is not null)
            {
                target = mods?.FirstOrDefault(mod => mod.ViewGroupKey == groupHeaderMod.ViewGroupKey);
            }
            else if (dropAfter && targetItem is not null && target?.ViewGroupKey is { IsGroup: true } groupKey &&
                     IsBeforeModGroupHeader(targetItem))
            {
                target = mods?.LastOrDefault(mod => mod.ViewGroupKey == groupKey) ?? target;
            }

            try
            {
                if (target is not null)
                {
                    var targetIndex = mods?.IndexOf(target) ?? -1;
                    if (targetIndex >= 0)
                    {
                        ViewModel.MoveModsToInsertionIndex(
                            payload.Mods,
                            targetIndex + (dropAfter ? 1 : 0),
                            target.GroupName,
                            preserveGroups: false);
                    }
                }
                else if (dropAtListEnd)
                {
                    ViewModel.MoveModsToInsertionIndex(
                        payload.Mods,
                        mods?.Count ?? 0,
                        string.Empty,
                        preserveGroups: false);
                }

                RestoreSelection(payload.Mods, scrollIntoView: false);
            }
            finally
            {
                ClearDropHighlight();
            }
            return;
        }

        if (e.Data.GetDataPresent(typeof(GroupDragPayload)))
        {
            e.Handled = true;
            var payload = (GroupDragPayload)e.Data.GetData(typeof(GroupDragPayload))!;
            if (!TryGetGroupDropTarget(e, payload, out var targetItem, out var groupHeader, out var dropAfter, out _, out var dropAtListEnd))
            {
                ClearDropHighlight();
                e.Effects = DragDropEffects.None;
                return;
            }

            var mods = ViewModel.SelectedProfile?.Mods;
            var draggedGroupMods = ViewModel.GetModGroupMods(payload.GroupName);
            var groupHeaderMod = groupHeader?.DataContext as ModEntry;
            var target = targetItem?.DataContext as ModEntry;
            if (groupHeaderMod is not null)
            {
                target = dropAfter
                    ? mods?.LastOrDefault(mod => mod.ViewGroupKey == groupHeaderMod.ViewGroupKey)
                    : mods?.FirstOrDefault(mod => mod.ViewGroupKey == groupHeaderMod.ViewGroupKey);
            }
            else if (dropAfter && target?.ViewGroupKey is { IsGroup: true } groupKey)
            {
                target = mods?.LastOrDefault(mod => mod.ViewGroupKey == groupKey) ?? target;
            }

            try
            {
                if (draggedGroupMods.Count > 0)
                {
                    if (target is not null)
                    {
                        var targetIndex = mods?.IndexOf(target) ?? -1;
                        if (targetIndex >= 0)
                        {
                            ViewModel.MoveModsToInsertionIndex(
                                draggedGroupMods,
                                targetIndex + (dropAfter ? 1 : 0),
                                preserveGroups: true);
                        }
                    }
                    else if (dropAtListEnd)
                    {
                        ViewModel.MoveModsToInsertionIndex(
                            draggedGroupMods,
                            mods?.Count ?? 0,
                            preserveGroups: true);
                    }
                }
            }
            finally
            {
                ClearDropHighlight();
            }

            return;
        }

        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            ViewModel.AddDroppedMods((string[])e.Data.GetData(DataFormats.FileDrop)!);
        }

        ClearDropHighlight();
    }

    private void ClearDropHighlight()
    {
        if (_dropTargetItem?.Template.FindName("GroupEndDropLine", _dropTargetItem) is Border { Background: not null } line)
        {
            line.ClearValue(Border.BackgroundProperty);
        }
        else if (_dropTargetItem is not null && FindVisualChild<Border>(_dropTargetItem, "RowChrome") is { } chrome)
        {
            chrome.ClearValue(Border.BorderBrushProperty);
            chrome.ClearValue(Border.BorderThicknessProperty);
        }

        if (_dropTargetGroupHeader is not null)
        {
            _dropTargetGroupHeader.ClearValue(Border.BorderBrushProperty);
            _dropTargetGroupHeader.ClearValue(Border.BorderThicknessProperty);
        }

        ListEndDropLine.Visibility = Visibility.Collapsed;
        ListEndDropLine.ClearValue(Border.BackgroundProperty);
        ListEndDropLine.ClearValue(FrameworkElement.MarginProperty);

        _dropTargetItem = null;
        _dropTargetGroupHeader = null;
        _dropAfter = false;
        _dropHeaderTop = false;
        _dropAtListEnd = false;
    }

    private List<ModEntry> GetSelectedModsInProfileOrder()
    {
        var selected = ModsList.SelectedItems.Cast<ModEntry>().ToHashSet();
        return ViewModel?.SelectedProfile?.Mods
            .Where(mod => selected.Contains(mod) && mod.IsVisibleInModList && !mod.IsGroupCollapsed)
            .ToList() ?? [];
    }

    private void ClearCollapsedSelections()
    {
        var collapsed = ModsList.SelectedItems
            .OfType<ModEntry>()
            .Where(mod => mod.IsGroupCollapsed || !mod.IsVisibleInModList)
            .ToArray();
        foreach (var mod in collapsed)
        {
            ModsList.SelectedItems.Remove(mod);
        }
    }

    private void MoveSelectedMods(
        IReadOnlyList<ModEntry> mods,
        bool moveToEnd,
        ContextMenu contextMenu)
    {
        if (moveToEnd)
        {
            ViewModel?.MoveModsToEnd(mods);
        }
        else
        {
            ViewModel?.MoveModsToStart(mods);
        }

        RestoreSelection(mods);
        contextMenu.IsOpen = false;
    }

    private void MoveSelectedModsWithinGroup(
        IReadOnlyList<ModEntry> mods,
        bool moveToEnd,
        ContextMenu contextMenu)
    {
        ViewModel?.MoveModsWithinGroupToBoundary(mods, moveToEnd);
        RestoreSelection(mods);
        contextMenu.IsOpen = false;
    }

    private void RestoreSelection(
        IReadOnlyList<ModEntry> mods,
        bool scrollIntoView = true,
        ModEntry? scrollTarget = null)
    {
        ModsList.SelectedItems.Clear();
        ModEntry? lastSelected = null;
        foreach (var mod in mods)
        {
            if (!mod.IsVisibleInModList || mod.IsGroupCollapsed)
            {
                continue;
            }

            ModsList.SelectedItems.Add(mod);
            lastSelected = mod;
        }

        if (scrollIntoView)
        {
            var target = scrollTarget is { IsVisibleInModList: true, IsGroupCollapsed: false }
                ? scrollTarget
                : lastSelected;
            if (target is not null)
            {
                ModsList.ScrollIntoView(target);
            }
        }
    }

    private void AddMoveToGroupItems(
        ContextMenu contextMenu,
        IReadOnlyList<ModEntry> mods,
        bool canEdit)
    {
        const int visibleGroupCount = 5;
        var groupNames = ViewModel?.GetModGroupNames() ?? [];
        var offset = 0;
        var destinationItems = new List<MenuItem>();
        MenuItem? previousItem = null;
        MenuItem? nextItem = null;

        void RefreshItems()
        {
            for (var index = 0; index < destinationItems.Count; index++)
            {
                destinationItems[index].Header = $"{Strings.Mod_MoveToGroup}: {groupNames[offset + index]}";
            }

            previousItem!.IsEnabled = canEdit && offset > 0;
            nextItem!.IsEnabled = canEdit && offset + destinationItems.Count < groupNames.Count;
        }

        void Scroll(int direction)
        {
            offset = Math.Clamp(
                offset + direction,
                0,
                Math.Max(0, groupNames.Count - destinationItems.Count));
            RefreshItems();
        }

        contextMenu.Items.Add(CreateLeftClickMenuItem(
            $"{Strings.Mod_MoveToGroup}: {Strings.Mod_NoGroup}",
            canEdit,
            () =>
            {
                ViewModel?.MoveModsToGroup(mods, string.Empty);
                contextMenu.IsOpen = false;
            }));
        previousItem = CreateLeftClickMenuItem("▲", false, () => Scroll(-1));
        previousItem.HorizontalContentAlignment = HorizontalAlignment.Center;
        previousItem.Padding = new Thickness(11, 2, 11, 2);
        previousItem.FontSize = 10;
        previousItem.ToolTip = Strings.Common_MoveUp;
        AutomationProperties.SetName(previousItem, Strings.Common_MoveUp);
        contextMenu.Items.Add(previousItem);
        for (var index = 0; index < Math.Min(visibleGroupCount, groupNames.Count); index++)
        {
            var visibleIndex = index;
            var item = CreateLeftClickMenuItem(
                string.Empty,
                canEdit,
                () =>
                {
                    var groupName = groupNames[offset + visibleIndex];
                    ViewModel?.MoveModsToGroup(mods, groupName);
                    contextMenu.IsOpen = false;
                });
            destinationItems.Add(item);
            contextMenu.Items.Add(item);
        }

        nextItem = CreateLeftClickMenuItem("▼", false, () => Scroll(1));
        nextItem.HorizontalContentAlignment = HorizontalAlignment.Center;
        nextItem.Padding = new Thickness(11, 2, 11, 2);
        nextItem.FontSize = 10;
        nextItem.ToolTip = Strings.Common_MoveDown;
        AutomationProperties.SetName(nextItem, Strings.Common_MoveDown);
        contextMenu.Items.Add(nextItem);
        contextMenu.PreviewMouseWheel += (_, e) =>
        {
            if (groupNames.Count > visibleGroupCount)
            {
                Scroll(e.Delta > 0 ? -1 : 1);
                e.Handled = true;
            }
        };
        RefreshItems();
    }

    private void CreateModGroup(IReadOnlyList<ModEntry> mods, ContextMenu contextMenu)
    {
        contextMenu.IsOpen = false;
        ShowGroupNamePrompt(Strings.Mod_CreateGroup, string.Empty, name =>
        {
            if (ViewModel?.CreateModGroup(mods, name) != true)
            {
                ViewModel?.DialogService.ShowError(Strings.Mod_CreateGroup, Strings.Mod_GroupNameExists);
            }
        });
    }

    private void ModGroupHeader_OnPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border header ||
            header.DataContext is not ModEntry { ShowsGroupHeader: true } groupMod)
        {
            return;
        }

        var groupName = groupMod.GroupName;
        var canEdit = ViewModel?.CanEditSelectedProfile == true;
        var groupEnabled = ViewModel?.GetModGroupMods(groupName).Any(mod => mod.IsEnabled) == true;
        var groupNames = ViewModel?.GetModGroupNames() ?? [];
        var isFiltered = IsModListFiltered();
        var canMoveUp = ViewModel?.CanMoveModGroupByOffset(groupName, -1) == true;
        var canMoveDown = ViewModel?.CanMoveModGroupByOffset(groupName, 1) == true;
        var canCollapseAll = !isFiltered && groupNames.Any(name => ViewModel?.IsModGroupCollapsed(name) != true);
        var canExpandAll = !isFiltered && (ViewModel?.SelectedProfile?.CollapsedModGroups.Count ?? 0) > 0;
        var contextMenu = new ContextMenu();
        contextMenu.Items.Add(CreateLeftClickMenuItem(
            Strings.Mod_EditInNewWindow,
            ViewModel is not null,
            () => OpenModListWindow(contextMenu)));
        contextMenu.Items.Add(new Separator());
        contextMenu.Items.Add(CreateLeftClickMenuItem(
            Strings.Mod_CollapseAllGroups,
            canCollapseAll,
            () =>
            {
                ViewModel?.SetAllModGroupsCollapsed(collapsed: true);
                ClearCollapsedSelections();
                contextMenu.IsOpen = false;
            }));
        contextMenu.Items.Add(CreateLeftClickMenuItem(
            Strings.Mod_ExpandAllGroups,
            canExpandAll,
            () =>
            {
                ViewModel?.SetAllModGroupsCollapsed(collapsed: false);
                contextMenu.IsOpen = false;
            }));
        contextMenu.Items.Add(new Separator());
        contextMenu.Items.Add(CreateLeftClickMenuItem(
            Strings.Mod_RenameGroup,
            canEdit,
            () => RenameModGroup(groupName, contextMenu)));
        contextMenu.Items.Add(CreateLeftClickMenuItem(
            Strings.Mod_DeleteGroup,
            canEdit,
            () =>
            {
                ViewModel?.DeleteModGroup(groupName);
                contextMenu.IsOpen = false;
            }));
        contextMenu.Items.Add(CreateLeftClickMenuItem(
            groupEnabled ? Strings.Mod_DisableGroup : Strings.Mod_EnableGroup,
            canEdit,
            () =>
            {
                ViewModel?.SetModGroupEnabled(groupName, !groupEnabled);
                contextMenu.IsOpen = false;
            }));
        contextMenu.Items.Add(new Separator());
        contextMenu.Items.Add(CreateLeftClickMenuItem(
            Strings.Common_MoveUp,
            canMoveUp,
            () =>
            {
                ViewModel?.MoveModGroupByOffset(groupName, -1);
                contextMenu.IsOpen = false;
            }));
        contextMenu.Items.Add(CreateLeftClickMenuItem(
            Strings.Common_MoveDown,
            canMoveDown,
            () =>
            {
                ViewModel?.MoveModGroupByOffset(groupName, 1);
                contextMenu.IsOpen = false;
            }));
        contextMenu.Items.Add(new Separator());
        contextMenu.Items.Add(CreateLeftClickMenuItem(
            Strings.Common_MoveFirst,
            canEdit,
            () =>
            {
                ViewModel?.MoveModGroupToStart(groupName);
                contextMenu.IsOpen = false;
            }));
        contextMenu.Items.Add(CreateLeftClickMenuItem(
            Strings.Common_MoveLast,
            canEdit,
            () =>
            {
                ViewModel?.MoveModGroupToEnd(groupName);
                contextMenu.IsOpen = false;
            }));
        contextMenu.PlacementTarget = header;
        contextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        contextMenu.IsOpen = true;
        e.Handled = true;
    }

    private void RenameModGroup(string oldName, ContextMenu contextMenu)
    {
        contextMenu.IsOpen = false;
        ShowGroupNamePrompt(Strings.Mod_RenameGroup, oldName, name =>
        {
            if (ViewModel?.RenameModGroup(oldName, name) != true)
            {
                ViewModel?.DialogService.ShowError(Strings.Mod_RenameGroup, Strings.Mod_GroupNameExists);
            }
        });
    }

    private void OpenModListWindow(ContextMenu contextMenu)
    {
        contextMenu.IsOpen = false;
        if (ViewModel is null)
        {
            return;
        }

        var owner = Window.GetWindow(this);
        if (owner is null || owner is ModListWindow)
        {
            return;
        }

        ModListWindow.Show(owner, ViewModel, UsePdaTheme);
    }

    private void ShowGroupNamePrompt(string title, string initialValue, Action<string> complete)
    {
        if (!UsePdaTheme)
        {
            var dialog = new TextPromptWindow(title, Strings.Mod_GroupNamePrompt, initialValue)
            {
                Owner = Window.GetWindow(this)
            };
            if (dialog.ShowDialog() == true)
            {
                complete(dialog.Value);
            }

            return;
        }

        _completeGroupNamePrompt = complete;
        GroupNamePromptTextBox.Text = initialValue;
        GroupNamePromptPanel.Visibility = Visibility.Visible;
        GroupNamePromptTextBox.Focus();
        GroupNamePromptTextBox.SelectAll();
    }

    private void CompleteGroupNamePrompt_OnClick(object sender, RoutedEventArgs e) => CompleteGroupNamePrompt();

    private void CancelGroupNamePrompt_OnClick(object sender, RoutedEventArgs e) => HideGroupNamePrompt();

    private void GroupNamePromptTextBox_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CompleteGroupNamePrompt();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            HideGroupNamePrompt();
            e.Handled = true;
        }
    }

    private void CompleteGroupNamePrompt()
    {
        var name = GroupNamePromptTextBox.Text.Trim();
        if (name.Length == 0)
        {
            return;
        }

        var complete = _completeGroupNamePrompt;
        HideGroupNamePrompt();
        complete?.Invoke(name);
    }

    private void HideGroupNamePrompt()
    {
        _completeGroupNamePrompt = null;
        GroupNamePromptPanel.Visibility = Visibility.Collapsed;
        GroupNamePromptTextBox.Clear();
    }

    private bool IsModListFiltered() => ViewModel is { } viewModel &&
                                        (!string.IsNullOrWhiteSpace(viewModel.ModSearchText) ||
                                         viewModel.SelectedModFilter != ModListFilter.All);

    private static MenuItem CreateLeftClickMenuItem(string header, bool isEnabled, Action action)
    {
        var item = new MenuItem
        {
            Header = header,
            IsEnabled = isEnabled
        };
        var armed = false;
        item.PreviewMouseDown += (_, args) =>
        {
            armed = args.ChangedButton == MouseButton.Left;
            if (armed)
            {
                item.CaptureMouse();
            }

            args.Handled = true;
        };
        item.PreviewMouseUp += (_, args) =>
        {
            var shouldInvoke = args.ChangedButton == MouseButton.Left && armed && item.IsMouseOver;
            armed = false;
            item.ReleaseMouseCapture();
            args.Handled = true;
            if (shouldInvoke)
            {
                action();
            }
        };
        return item;
    }

    private void SetDropHighlight(
        ListViewItem? item,
        Border? groupHeader,
        bool after,
        bool headerTop,
        bool dropAtListEnd)
    {
        var brush = new SolidColorBrush(Color.FromRgb(0xCC, 0xCC, 0x00));
        if (dropAtListEnd)
        {
            var y = 0d;
            for (var index = ModsList.Items.Count - 1; index >= 0; index--)
            {
                if (ModsList.ItemContainerGenerator.ContainerFromIndex(index) is FrameworkElement lastContainer &&
                    lastContainer.ActualHeight > 0)
                {
                    var bottom = lastContainer.TranslatePoint(new Point(0, lastContainer.ActualHeight), ModsList).Y;
                    y = Math.Clamp(bottom + 2, 0, Math.Max(0, ModsList.ActualHeight - ListEndDropLine.Height));
                    break;
                }
            }

            ListEndDropLine.Background = brush;
            ListEndDropLine.Margin = new Thickness(0, y, 0, 0);
            ListEndDropLine.Visibility = Visibility.Visible;
            return;
        }

        if (groupHeader is not null)
        {
            groupHeader.BorderBrush = brush;
            groupHeader.BorderThickness = headerTop
                ? new Thickness(0, 2, 0, 1)
                : new Thickness(0, 1, 0, 2);
            return;
        }

        if (after && item is not null && IsBeforeModGroupHeader(item) &&
            item.Template.FindName("GroupEndDropLine", item) is Border line)
        {
            line.Background = brush;
            return;
        }

        var chrome = item is null ? null : FindVisualChild<Border>(item, "RowChrome");
        if (chrome is null)
        {
            return;
        }

        chrome.BorderBrush = brush;
        chrome.BorderThickness = after ? new Thickness(0, 0, 0, 2) : new Thickness(0, 2, 0, 0);
    }

    private void AutoScroll(DragEventArgs e)
    {
        var scrollViewer = FindVisualChild<ScrollViewer>(ModsList);
        if (scrollViewer is null)
        {
            return;
        }

        var viewport = scrollViewer.Template?.FindName("PART_ScrollContentPresenter", scrollViewer) as FrameworkElement
                       ?? ModsList;
        const double edge = 32;
        if (viewport.ActualHeight <= edge * 2)
        {
            return;
        }

        var position = e.GetPosition(viewport);
        if (position.Y < edge)
        {
            scrollViewer.ScrollToVerticalOffset(scrollViewer.VerticalOffset - 18);
        }
        else if (position.Y > viewport.ActualHeight - edge)
        {
            scrollViewer.ScrollToVerticalOffset(scrollViewer.VerticalOffset + 18);
        }
    }

    private void ModsList_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not ListView listView || listView.View is not GridView gridView || gridView.Columns.Count < 4)
        {
            return;
        }

        var fixedWidth = gridView.Columns[0].Width +
                         gridView.Columns[1].Width +
                         gridView.Columns[2].Width +
                         SystemParameters.VerticalScrollBarWidth;
        const double layoutSafetyMargin = 4;
        var available = listView.ActualWidth - fixedWidth - layoutSafetyMargin;
        if (available > 80)
        {
            gridView.Columns[3].Width = available;
        }
    }

    private static bool IsInteractiveDragSource(DependencyObject source)
    {
        return FindAncestor<System.Windows.Controls.Primitives.ButtonBase>(source) is not null ||
               FindAncestor<TextBox>(source) is not null ||
               FindAncestor<Grid>(source) is { Name: "ActionRail" };
    }

    private static DependencyObject? GetParent(DependencyObject current)
    {
        return current is Visual or System.Windows.Media.Media3D.Visual3D
            ? VisualTreeHelper.GetParent(current)
            : LogicalTreeHelper.GetParent(current);
    }

    private static bool IsDescendantOf(DependencyObject? current, DependencyObject ancestor)
    {
        while (current is not null)
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }

            current = GetParent(current);
        }

        return false;
    }

    private static T? FindAncestor<T>(DependencyObject current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T typed)
            {
                return typed;
            }

            current = GetParent(current)!;
        }

        return null;
    }

    private static T? FindAncestor<T>(DependencyObject current, string name) where T : FrameworkElement
    {
        while (current is not null)
        {
            if (current is T typed && typed.Name == name)
            {
                return typed;
            }

            current = GetParent(current)!;
        }

        return null;
    }

    private static T? FindVisualChild<T>(DependencyObject parent, string? childName = null) where T : FrameworkElement
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T typed && (childName is null || typed.Name == childName))
            {
                return typed;
            }

            var found = FindVisualChild<T>(child, childName);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }
}
