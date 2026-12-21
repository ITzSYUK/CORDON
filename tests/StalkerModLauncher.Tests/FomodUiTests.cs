using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using StalkerModLauncher.Infrastructure;
using StalkerModLauncher.Models;
using StalkerModLauncher.Resources;
using StalkerModLauncher.Services;
using StalkerModLauncher.Services.Fomod;
using StalkerModLauncher.Themes;
using StalkerModLauncher.ViewModels;
using StalkerModLauncher.Views;
using StalkerModLauncher.Views.Controls;
using Xunit;

namespace StalkerModLauncher.Tests;

[Collection("Fomod UI")]
public sealed class FomodUiTests
{
    [Fact]
    public void ClassicAndBothPdaThemesPassWizardSmokeTest()
    {
        RunSta(() =>
        {
            var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            application.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/CORDON;component/Themes/Palette.xaml", UriKind.Relative)
            });
            application.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/CORDON;component/Themes/SharedStyles.xaml", UriKind.Relative)
            });
            application.Resources = ReadAppResources();
            Exception? failure = null;
            application.Dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    ProfileImportUiTests.VerifyPreview(false, false, 900, 550);
                    ProfileImportUiTests.VerifyPreview(true, false, 908, 521);
                    ProfileImportUiTests.VerifyPreview(true, true, 959, 424);
                    PdaThemeSelector.UseNewTheme = false;
                    StorageMigrationWindowRenders();
                    await StorageMigrationPageBlocksNavigationDuringTransferAsync();
                    ScreenshotsViewsUseViewportLoading();
                    ClassicGlassHeaderAndOverviewRender();
                    ClassicDialogButtonsUseGlassStylesWithoutAffectingPda();
                    GlassBackdropsDoNotLeakWhenUnloaded();
                    ConflictExplorerAndModPanelApplyThemeStylesCorrectly();
                    await ModListScrollResetsWhenProfileChangesAsync();
                    await ModListDropsAtGroupBoundariesAsync();
                    await ModListSelectionUngroupedDropAndGroupDragAsync();
                    ProfileCreationRendersAndNavigates("classic");
                    ProfileCreationRendersAndNavigates("pda");
                    ProfileCreationRendersAndNavigates("pda-new");
                    ProfileSettingsSelectsWorkspace("classic");
                    ProfileSettingsSelectsWorkspace("pda");
                    ProfileSettingsSelectsWorkspace("pda-new");
                    WizardRendersNavigatesAndInstallsThroughBoundControls("classic");
                    WizardRendersNavigatesAndInstallsThroughBoundControls("pda");
                    WizardRendersNavigatesAndInstallsThroughBoundControls("pda-new");
                    await LauncherSettingsImportButtonRendersAndRunsAsync("classic");
                    await LauncherSettingsImportButtonRendersAndRunsAsync("pda");
                    await LauncherSettingsImportButtonRendersAndRunsAsync("pda-new");
                    ClassicWindowCloseCancelsAndPdaPageReplacementCancels();
                    await FolderRequestsUseExistingWizardForBothInterfacesAsync(application);
                }
                catch (Exception ex) { failure = ex; }
                finally { application.Shutdown(); }
            }));
            application.Run();
            if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        });
    }

    private static async Task ModListScrollResetsWhenProfileChangesAsync()
    {
        var panel = new ModPanelView { Resources = ReadAppResources() };
        var mods = Enumerable.Range(1, 100).Select(i => new ModEntry { Name = $"Mod {i}" }).ToArray();
        panel.DataContext = new { SelectedProfile = new ModProfile(), FilteredMods = mods };
        Layout(panel, 800, 500);
        await panel.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Loaded);
        var list = Assert.IsType<ListView>(panel.FindName("ModsList"));
        var scroll = Descendants<ScrollViewer>(list).First();
        scroll.ScrollToEnd();
        panel.UpdateLayout();
        Assert.True(scroll.VerticalOffset > 0);

        panel.DataContext = new { SelectedProfile = new ModProfile(), FilteredMods = mods };
        await panel.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Loaded);
        panel.UpdateLayout();
        Assert.Equal(0, scroll.VerticalOffset);
    }

    private static async Task ModListDropsAtGroupBoundariesAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "CordonModGroupDrop", Guid.NewGuid().ToString("N"));
        var model = MainViewModelTests.CreateViewModel(root);
        try
        {
            await MainViewModelTests.WaitForSettingsLoadedAsync(model);
            foreach (var theme in new[] { "classic", "pda", "pda-new" })
            {
                PdaThemeSelector.UseNewTheme = theme == "pda-new";
                var visibleMain = new ModEntry { Name = "Visible main mod", GroupName = "MAIN" };
                var lastMain = new ModEntry { Name = "Last main mod", GroupName = "MAIN" };
                var first = new ModEntry { Name = "First addition", GroupName = "ADDITIONS" };
                var second = new ModEntry { Name = "Visible second addition", GroupName = "ADDITIONS" };
                var dragged = new ModEntry { Name = "Visible Old World Uniques", GroupName = "ADDITIONS" };
                var profile = new ModProfile { Name = "Group drop", Mods = new([visibleMain, lastMain, first, second, dragged]) };
                model.AddCreatedProfile(profile);
                model.ModSearchText = theme == "classic" ? string.Empty : "Visible";

                var panel = new ModPanelView { DataContext = model, UsePdaTheme = theme != "classic" };
                Layout(panel, 800, 500);
                var list = Assert.IsType<ListView>(panel.FindName("ModsList"));
                var header = Assert.Single(
                    Descendants<Border>(list),
                    border => border.Name == "ModGroupHeader" && border.Visibility == Visibility.Visible &&
                              border.DataContext is ModEntry { GroupName: "ADDITIONS" });
                Assert.Same(theme == "classic" ? first : second, header.DataContext);

                var payloadType = typeof(ModPanelView).GetNestedType("ModDragPayload", BindingFlags.NonPublic)!;
                var payload = Activator.CreateInstance(payloadType, (object)new[] { dragged })!;
                var data = new DataObject(payloadType, payload);
                var dragEventConstructor = Assert.Single(typeof(DragEventArgs).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic));
                DragDropEffects RaiseDragEvent(FrameworkElement element, RoutedEvent routedEvent, double heightFraction)
                {
                    var point = new Point(element.ActualWidth / 2, element.ActualHeight * heightFraction);
                    var args = (DragEventArgs)dragEventConstructor.Invoke([data, DragDropKeyStates.LeftMouseButton, DragDropEffects.Move, element, point]);
                    args.RoutedEvent = routedEvent;
                    element.RaiseEvent(args);
                    Assert.True(args.Handled);
                    return args.Effects;
                }

                var headerThickness = header.BorderThickness;
                Assert.Equal(DragDropEffects.Move, RaiseDragEvent(header, DragDrop.DragOverEvent, 0.75));
                Assert.Equal(DragDropEffects.None, RaiseDragEvent(header, DragDrop.DropEvent, 0.25));
                Assert.Equal(DragDropEffects.None, RaiseDragEvent(header, DragDrop.DragOverEvent, 0.25));
                Assert.Equal(headerThickness, header.BorderThickness);
                Assert.Equal(new[] { visibleMain, lastMain, first, second, dragged }, profile.Mods);

                var firstRow = Assert.IsType<ListViewItem>(list.ItemContainerGenerator.ContainerFromItem(header.DataContext));
                var body = Assert.IsType<Grid>(firstRow.Template.FindName("ModBody", firstRow));
                Assert.Equal(DragDropEffects.Move, RaiseDragEvent(body, DragDrop.DragOverEvent, 0.25));
                Assert.True(header.BorderThickness.Bottom > header.BorderThickness.Top);
                Assert.Equal(DragDropEffects.Move, RaiseDragEvent(header, DragDrop.DragOverEvent, 0.75));
                Assert.True(header.BorderThickness.Bottom > header.BorderThickness.Top);
                RaiseDragEvent(header, DragDrop.DropEvent, 0.75);

                Assert.Equal(new[] { visibleMain, lastMain, dragged, first, second }, profile.Mods);
                Assert.Equal("ADDITIONS", dragged.GroupName);

                var precedingRow = Assert.IsType<ListViewItem>(list.ItemContainerGenerator.ContainerFromItem(
                    theme == "classic" ? lastMain : visibleMain));
                var precedingBody = Assert.IsType<Grid>(precedingRow.Template.FindName("ModBody", precedingRow));
                var dropLine = Assert.IsType<Border>(precedingRow.Template.FindName("GroupEndDropLine", precedingRow));
                Assert.Equal(DragDropEffects.Move, RaiseDragEvent(precedingBody, DragDrop.DragOverEvent, 0.75));
                Assert.NotNull(dropLine.Background);
                Assert.True(dropLine.TranslatePoint(new Point(0, dropLine.ActualHeight), precedingBody).Y < precedingBody.ActualHeight);
                RaiseDragEvent(precedingBody, DragDrop.DropEvent, 0.75);
                Assert.Null(dropLine.Background);
                Assert.Equal(new[] { visibleMain, lastMain, dragged, first, second }, profile.Mods);
                Assert.Equal("MAIN", dragged.GroupName);
            }
        }
        finally
        {
            PdaThemeSelector.UseNewTheme = false;
            await model.CleanupAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static async Task ModListSelectionUngroupedDropAndGroupDragAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "CordonModListUx", Guid.NewGuid().ToString("N"));
        var model = MainViewModelTests.CreateViewModel(root);
        try
        {
            await MainViewModelTests.WaitForSettingsLoadedAsync(model);
            var modPayloadType = typeof(ModPanelView).GetNestedType("ModDragPayload", BindingFlags.NonPublic)!;
            var groupPayloadType = typeof(ModPanelView).GetNestedType("GroupDragPayload", BindingFlags.NonPublic)!;
            var dragEventConstructor = Assert.Single(typeof(DragEventArgs).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic));

            foreach (var theme in new[] { "classic", "pda", "pda-new" })
            {
                PdaThemeSelector.UseNewTheme = theme == "pda-new";
                var anomaly = new ModEntry { Name = "S.T.A.L.K.E.R. Anomaly", IsEnabled = true };
                var oldWorldAddon = new ModEntry { Name = "Old World Addon 1.5.2", IsEnabled = true };
                var mainMcm = new ModEntry { Name = "Old World MCM", GroupName = "MAIN", IsEnabled = true };
                var mcmWrapper = new ModEntry { Name = "MCM Key Wrapper", GroupName = "MAIN", IsEnabled = true };
                var add1 = new ModEntry { Name = "Addition 1", GroupName = "ADDITIONS", IsEnabled = true };
                var add2 = new ModEntry { Name = "Addition 2", GroupName = "ADDITIONS", IsEnabled = false };
                var profile = new ModProfile
                {
                    Name = $"UX {theme}",
                    Mods = new([anomaly, oldWorldAddon, mainMcm, mcmWrapper, add1, add2])
                };
                model.AddCreatedProfile(profile);
                model.ModSearchText = string.Empty;

                var panel = new ModPanelView { DataContext = model, UsePdaTheme = theme != "classic" };
                Layout(panel, 800, 600);
                var list = Assert.IsType<ListView>(panel.FindName("ModsList"));
                var listEndLine = Assert.IsType<Border>(panel.FindName("ListEndDropLine"));

                // 1. Selecting first mod of a group never puts ModGroupHeader inside RowChrome.
                list.SelectedItem = mainMcm;
                panel.UpdateLayout();
                var mainFirstRow = Assert.IsType<ListViewItem>(list.ItemContainerGenerator.ContainerFromItem(mainMcm));
                var mainHeader = Assert.IsType<Border>(mainFirstRow.Template.FindName("ModGroupHeader", mainFirstRow));
                var mainChrome = Assert.IsType<Border>(mainFirstRow.Template.FindName("RowChrome", mainFirstRow));
                Assert.DoesNotContain(mainHeader, Descendants<Border>(mainChrome));
                Assert.Equal(Visibility.Visible, mainHeader.Visibility);

                // Group counter badge reflects enabled/total and live-updates.
                var addHeader = Assert.Single(
                    Descendants<Border>(list),
                    border => border.Name == "ModGroupHeader" && border.Visibility == Visibility.Visible &&
                              border.DataContext is ModEntry { GroupName: "ADDITIONS" });
                var addBadge = Assert.Single(Descendants<TextBlock>(addHeader), tb => tb.Name == "GroupCountBadge");
                Assert.Equal("1/2", addBadge.Text);
                add2.IsEnabled = true;
                Assert.Equal("2/2", addBadge.Text);

                // Radiation icon checkbox stays perfectly circular (equal rendered pixel width & height).
                var radiationCheckBox = Assert.Single(Descendants<CheckBox>(mainFirstRow));
                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(22, 22, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                rtb.Render(radiationCheckBox);
                var pixels = new byte[22 * 22 * 4];
                rtb.CopyPixels(pixels, 22 * 4, 0);
                int minX = 22, maxX = -1, minY = 22, maxY = -1;
                for (var py = 0; py < 22; py++)
                {
                    for (var px = 0; px < 22; px++)
                    {
                        if (pixels[(py * 22 + px) * 4 + 3] > 32)
                        {
                            if (px < minX) minX = px;
                            if (px > maxX) maxX = px;
                            if (py < minY) minY = py;
                            if (py > maxY) maxY = py;
                        }
                    }
                }

                Assert.Equal(maxX - minX + 1, maxY - minY + 1);

                DragDropEffects RaiseDragEvent(DataObject data, FrameworkElement element, RoutedEvent routedEvent, double heightFraction, bool expectHandled = true)
                {
                    var point = new Point(element.ActualWidth / 2, element.ActualHeight * heightFraction);
                    var args = (DragEventArgs)dragEventConstructor.Invoke([data, DragDropKeyStates.LeftMouseButton, DragDropEffects.Move, element, point]);
                    args.RoutedEvent = routedEvent;
                    element.RaiseEvent(args);
                    if (expectHandled)
                    {
                        Assert.True(args.Handled);
                    }
                    return args.Effects;
                }

                // 2. Dropping MCM Key Wrapper under ungrouped Old World Addon 1.5.2 (before MAIN header) succeeds.
                var modData = new DataObject(modPayloadType, Activator.CreateInstance(modPayloadType, (object)new[] { mcmWrapper })!);
                var addonRow = Assert.IsType<ListViewItem>(list.ItemContainerGenerator.ContainerFromItem(oldWorldAddon));
                var addonBody = Assert.IsType<Grid>(addonRow.Template.FindName("ModBody", addonRow));
                var addonDropLine = Assert.IsType<Border>(addonRow.Template.FindName("GroupEndDropLine", addonRow));
                Assert.Equal(DragDropEffects.Move, RaiseDragEvent(modData, addonBody, DragDrop.DragOverEvent, 0.75));
                Assert.NotNull(addonDropLine.Background);
                Assert.Equal(DragDropEffects.Move, RaiseDragEvent(modData, addonBody, DragDrop.DropEvent, 0.75));
                Assert.Null(addonDropLine.Background);
                Assert.Equal(new[] { anomaly, oldWorldAddon, mcmWrapper, mainMcm, add1, add2 }, profile.Mods);
                Assert.Equal(string.Empty, mcmWrapper.GroupName);

                // 3. ClearDropHighlight uses ClearValue so selection trigger border still works on RowChrome.
                var anomalyRow = Assert.IsType<ListViewItem>(list.ItemContainerGenerator.ContainerFromItem(anomaly));
                var anomalyChrome = Assert.IsType<Border>(anomalyRow.Template.FindName("RowChrome", anomalyRow));
                var anomalyBody = Assert.IsType<Grid>(anomalyRow.Template.FindName("ModBody", anomalyRow));
                Assert.Equal(DragDropEffects.Move, RaiseDragEvent(modData, anomalyBody, DragDrop.DragOverEvent, 0.25));
                RaiseDragEvent(modData, list, DragDrop.DragLeaveEvent, 0.5, expectHandled: false);
                Assert.Equal(DependencyProperty.UnsetValue, anomalyChrome.ReadLocalValue(Border.BorderBrushProperty));
                Assert.Equal(DependencyProperty.UnsetValue, anomalyChrome.ReadLocalValue(Border.BorderThicknessProperty));

                // 4. Column header and top non-item area reject drop instead of moving mod to end.
                var columnHeader = Descendants<GridViewColumnHeader>(list).First(h => h.ActualHeight > 0);
                Assert.Equal(DragDropEffects.None, RaiseDragEvent(modData, columnHeader, DragDrop.DragOverEvent, 0.5));
                Assert.Equal(DragDropEffects.None, RaiseDragEvent(modData, columnHeader, DragDrop.DropEvent, 0.5));
                Assert.Equal(DragDropEffects.None, RaiseDragEvent(modData, list, DragDrop.DragOverEvent, 0.01));
                Assert.Equal(DragDropEffects.None, RaiseDragEvent(modData, list, DragDrop.DropEvent, 0.01));
                Assert.Equal(new[] { anomaly, oldWorldAddon, mcmWrapper, mainMcm, add1, add2 }, profile.Mods);

                // 5. Empty space at bottom of list shows ListEndDropLine and appends ungrouped.
                Assert.Equal(DragDropEffects.Move, RaiseDragEvent(modData, list, DragDrop.DragOverEvent, 0.95));
                Assert.Equal(Visibility.Visible, listEndLine.Visibility);
                Assert.Equal(DragDropEffects.Move, RaiseDragEvent(modData, list, DragDrop.DropEvent, 0.95));
                Assert.Equal(Visibility.Collapsed, listEndLine.Visibility);
                Assert.Equal(new[] { anomaly, oldWorldAddon, mainMcm, add1, add2, mcmWrapper }, profile.Mods);
                Assert.Equal(string.Empty, mcmWrapper.GroupName);

                // 6. Dragging a whole group by header moves the group cleanly without splitting other groups.
                var groupPayload = Activator.CreateInstance(groupPayloadType, "ADDITIONS")!;
                var groupData = new DataObject(groupPayloadType, groupPayload);
                var oldWorldRow = Assert.IsType<ListViewItem>(list.ItemContainerGenerator.ContainerFromItem(oldWorldAddon));
                var oldWorldBody = Assert.IsType<Grid>(oldWorldRow.Template.FindName("ModBody", oldWorldRow));
                Assert.Equal(DragDropEffects.Move, RaiseDragEvent(groupData, oldWorldBody, DragDrop.DragOverEvent, 0.25));
                Assert.Equal(DragDropEffects.Move, RaiseDragEvent(groupData, oldWorldBody, DragDrop.DropEvent, 0.25));
                Assert.Equal(new[] { anomaly, add1, add2, oldWorldAddon, mainMcm, mcmWrapper }, profile.Mods);
                Assert.Equal("ADDITIONS", add1.GroupName);
                Assert.Equal("ADDITIONS", add2.GroupName);

                // Dropping a group onto the middle of an expanded group (first mod body of 2-mod ADDITIONS) is blocked.
                var mainGroupPayload = Activator.CreateInstance(groupPayloadType, "MAIN")!;
                var mainGroupData = new DataObject(groupPayloadType, mainGroupPayload);
                panel.UpdateLayout();
                var add1Row = Assert.IsType<ListViewItem>(list.ItemContainerGenerator.ContainerFromItem(add1));
                var add1Body = Assert.IsType<Grid>(add1Row.Template.FindName("ModBody", add1Row));
                Assert.Equal(DragDropEffects.None, RaiseDragEvent(mainGroupData, add1Body, DragDrop.DragOverEvent, 0.75));

                // Dropping a group onto a collapsed group's bottom half places it right after the collapsed group.
                model.SetModGroupCollapsed("ADDITIONS", collapsed: true);
                panel.UpdateLayout();
                var collapsedAddHeader = Assert.Single(
                    Descendants<Border>(list),
                    border => border.Name == "ModGroupHeader" && border.Visibility == Visibility.Visible &&
                              border.DataContext is ModEntry { GroupName: "ADDITIONS" });
                var collapsedAddRow = Assert.IsType<ListViewItem>(list.ItemContainerGenerator.ContainerFromItem(add1));
                var collapsedAddChrome = Assert.IsType<Border>(collapsedAddRow.Template.FindName("RowChrome", collapsedAddRow));
                Assert.Equal(Visibility.Collapsed, collapsedAddChrome.Visibility);
                Assert.False(collapsedAddRow.Focusable);
                Assert.Equal(DragDropEffects.Move, RaiseDragEvent(mainGroupData, collapsedAddHeader, DragDrop.DragOverEvent, 0.75));
                Assert.Equal(DragDropEffects.Move, RaiseDragEvent(mainGroupData, collapsedAddHeader, DragDrop.DropEvent, 0.75));
                Assert.Equal(new[] { anomaly, add1, add2, mainMcm, oldWorldAddon, mcmWrapper }, profile.Mods);
                Assert.Equal("MAIN", mainMcm.GroupName);

                // Dragging a collapsed 2-mod group never leaves SelectedMod on a hidden or collapsed mod.
                var collapsedGroupData = new DataObject(groupPayloadType, Activator.CreateInstance(groupPayloadType, "ADDITIONS")!);
                var mcmEndRow = Assert.IsType<ListViewItem>(list.ItemContainerGenerator.ContainerFromItem(mcmWrapper));
                var mcmEndBody = Assert.IsType<Grid>(mcmEndRow.Template.FindName("ModBody", mcmEndRow));
                Assert.Equal(DragDropEffects.Move, RaiseDragEvent(collapsedGroupData, mcmEndBody, DragDrop.DropEvent, 0.75));
                Assert.True(model.SelectedMod is null || (model.SelectedMod.IsVisibleInModList && !model.SelectedMod.IsGroupCollapsed));
                // Move ADDITIONS back after anomaly for the remaining assertions.
                var anomalyDropRow = Assert.IsType<ListViewItem>(list.ItemContainerGenerator.ContainerFromItem(anomaly));
                var anomalyDropBody = Assert.IsType<Grid>(anomalyDropRow.Template.FindName("ModBody", anomalyDropRow));
                Assert.Equal(DragDropEffects.Move, RaiseDragEvent(collapsedGroupData, anomalyDropBody, DragDrop.DropEvent, 0.75));
                Assert.Equal(new[] { anomaly, add1, add2, mainMcm, oldWorldAddon, mcmWrapper }, profile.Mods);

                // Collapsed group header mod cannot be deleted, toggled, or stepped via keyboard shortcuts.
                list.SelectedItems.Clear();
                list.SelectedItems.Add(add1);
                Assert.False(panel.HandleModListKeyDown(System.Windows.Input.Key.Space, System.Windows.Input.ModifierKeys.None, list));
                Assert.False(panel.HandleModListKeyDown(System.Windows.Input.Key.Delete, System.Windows.Input.ModifierKeys.None, list));
                Assert.False(panel.HandleModListKeyDown(System.Windows.Input.Key.Down, System.Windows.Input.ModifierKeys.Alt, list));
                Assert.Contains(add1, profile.Mods);
                Assert.True(add1.IsEnabled);

                // Double-clicking a group header does not open Conflict Explorer.
                var conflictRequests = 0;
                void OnConflictRequest(object? _, ModEntry? __) => conflictRequests++;
                model.ConflictExplorerRequested += OnConflictRequest;
                try
                {
                    var doubleClickArgs = new System.Windows.Input.MouseButtonEventArgs(
                        System.Windows.Input.Mouse.PrimaryDevice,
                        0,
                        System.Windows.Input.MouseButton.Left)
                    {
                        RoutedEvent = Control.MouseDoubleClickEvent
                    };
                    collapsedAddHeader.RaiseEvent(doubleClickArgs);
                    Assert.Equal(0, conflictRequests);
                }
                finally
                {
                    model.ConflictExplorerRequested -= OnConflictRequest;
                }

                // Long group name keeps GroupCountBadge visible inside ModGroupHeader bounds.
                var longGroupName = new string('G', 140);
                Assert.True(model.RenameModGroup("ADDITIONS", longGroupName));
                panel.UpdateLayout();
                var longHeader = Assert.Single(
                    Descendants<Border>(list),
                    border => border.Name == "ModGroupHeader" && border.Visibility == Visibility.Visible &&
                              border.DataContext is ModEntry { GroupName: var g } && g == longGroupName);
                var longBadge = Assert.Single(Descendants<TextBlock>(longHeader), tb => tb.Name == "GroupCountBadge");
                var badgeRight = longBadge.TranslatePoint(new Point(longBadge.ActualWidth, 0), longHeader).X;
                Assert.True(longBadge.ActualWidth > 0);
                Assert.True(badgeRight <= longHeader.ActualWidth + 0.5);
                Assert.True(model.RenameModGroup(longGroupName, "ADDITIONS"));
                panel.UpdateLayout();

                // 7. Keyboard shortcuts: Ctrl+F, Space, Alt+Up/Down, Delete.
                var searchBox = Assert.IsType<TextBox>(panel.FindName("ModSearchBox"));
                model.ModSearchText = "Old";
                Assert.True(panel.HandlePanelKeyDown(System.Windows.Input.Key.F, System.Windows.Input.ModifierKeys.Control));
                Assert.Equal("Old", searchBox.SelectedText);
                model.ModSearchText = string.Empty;
                panel.UpdateLayout();

                list.SelectedItems.Clear();
                list.SelectedItems.Add(oldWorldAddon);
                list.SelectedItems.Add(mcmWrapper);
                Assert.True(oldWorldAddon.IsEnabled);
                Assert.True(mcmWrapper.IsEnabled);
                Assert.True(panel.HandleModListKeyDown(System.Windows.Input.Key.Space, System.Windows.Input.ModifierKeys.None, list));
                Assert.False(oldWorldAddon.IsEnabled);
                Assert.False(mcmWrapper.IsEnabled);
                // Space key repeat is swallowed without flapping IsEnabled, and CheckBox keeps its own Space handling.
                Assert.True(panel.HandleModListKeyDown(System.Windows.Input.Key.Space, System.Windows.Input.ModifierKeys.None, list, isRepeat: true));
                Assert.False(oldWorldAddon.IsEnabled);
                Assert.False(panel.HandleModListKeyDown(System.Windows.Input.Key.Space, System.Windows.Input.ModifierKeys.None, radiationCheckBox));
                Assert.False(oldWorldAddon.IsEnabled);
                Assert.True(panel.HandleModListKeyDown(System.Windows.Input.Key.Space, System.Windows.Input.ModifierKeys.None, list));
                Assert.True(oldWorldAddon.IsEnabled);
                Assert.True(mcmWrapper.IsEnabled);

                Assert.True(panel.HandleModListKeyDown(System.Windows.Input.Key.Up, System.Windows.Input.ModifierKeys.Alt, list));
                Assert.Equal(new[] { anomaly, add1, add2, oldWorldAddon, mcmWrapper, mainMcm }, profile.Mods);
                Assert.Equal(2, list.SelectedItems.Count);
                Assert.True(panel.HandleModListKeyDown(System.Windows.Input.Key.Down, System.Windows.Input.ModifierKeys.Alt, list));
                Assert.Equal(new[] { anomaly, add1, add2, mainMcm, oldWorldAddon, mcmWrapper }, profile.Mods);

                profile.IsRunning = true;
                Assert.False(panel.HandleModListKeyDown(System.Windows.Input.Key.Delete, System.Windows.Input.ModifierKeys.None, list));
                Assert.Equal(6, profile.Mods.Count);
                Assert.True(panel.HandlePanelKeyDown(System.Windows.Input.Key.F, System.Windows.Input.ModifierKeys.Control));
                profile.IsRunning = false;

                list.SelectedItems.Clear();
                list.SelectedItems.Add(mcmWrapper);
                Assert.True(panel.HandleModListKeyDown(System.Windows.Input.Key.Delete, System.Windows.Input.ModifierKeys.None, list));
                Assert.DoesNotContain(mcmWrapper, profile.Mods);

                // 8. AutoScroll uses main PART_ScrollContentPresenter (not header presenter):
                //    middle drag does not scroll; bottom/top viewport edges scroll down/up.
                for (var index = 0; index < 30; index++)
                {
                    profile.Mods.Add(new ModEntry { Name = $"Scroll mod {index}", IsEnabled = true });
                }

                panel.UpdateLayout();
                var scrollViewer = Descendants<ScrollViewer>(list).First();
                var viewport = Assert.IsAssignableFrom<FrameworkElement>(
                    scrollViewer.Template.FindName("PART_ScrollContentPresenter", scrollViewer));
                Assert.True(viewport.ActualHeight > 100);
                Assert.True(scrollViewer.ScrollableHeight > 0);
                scrollViewer.ScrollToTop();
                panel.UpdateLayout();

                var scrollModData = new DataObject(modPayloadType, Activator.CreateInstance(modPayloadType, (object)new[] { profile.Mods[0] })!);
                var middleArgs = (DragEventArgs)dragEventConstructor.Invoke([
                    scrollModData,
                    DragDropKeyStates.LeftMouseButton,
                    DragDropEffects.Move,
                    viewport,
                    new Point(viewport.ActualWidth / 2, viewport.ActualHeight / 2)
                ]);
                middleArgs.RoutedEvent = DragDrop.DragOverEvent;
                viewport.RaiseEvent(middleArgs);
                panel.UpdateLayout();
                Assert.Equal(0, scrollViewer.VerticalOffset);

                var bottomArgs = (DragEventArgs)dragEventConstructor.Invoke([
                    scrollModData,
                    DragDropKeyStates.LeftMouseButton,
                    DragDropEffects.Move,
                    viewport,
                    new Point(viewport.ActualWidth / 2, viewport.ActualHeight - 8)
                ]);
                bottomArgs.RoutedEvent = DragDrop.DragOverEvent;
                viewport.RaiseEvent(bottomArgs);
                panel.UpdateLayout();
                var afterBottom = scrollViewer.VerticalOffset;
                Assert.True(afterBottom > 0);

                var topArgs = (DragEventArgs)dragEventConstructor.Invoke([
                    scrollModData,
                    DragDropKeyStates.LeftMouseButton,
                    DragDropEffects.Move,
                    viewport,
                    new Point(viewport.ActualWidth / 2, 8)
                ]);
                topArgs.RoutedEvent = DragDrop.DragOverEvent;
                viewport.RaiseEvent(topArgs);
                panel.UpdateLayout();
                Assert.True(scrollViewer.VerticalOffset < afterBottom);
            }
        }
        finally
        {
            PdaThemeSelector.UseNewTheme = false;
            await model.CleanupAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void ScreenshotsViewsUseViewportLoading()
    {
        using var classicViewModel = new ScreenshotsViewModel(new ModProfile(), new ScreenshotClipboardService());
        using var pdaViewModel = new ScreenshotsViewModel(new ModProfile(), new ScreenshotClipboardService());
        var classic = new ScreenshotsWindow(classicViewModel) { Resources = ReadAppResources() };
        var classicContent = Assert.IsAssignableFrom<FrameworkElement>(classic.Content);
        Layout(classicContent, 800, 500);
        Assert.Contains(Descendants<ScrollViewer>(classicContent), ScreenshotViewportBehavior.GetEnabled);
        Assert.NotNull(classic.FindName("ScreenshotDock"));
        var classicPreviewGrid = Assert.IsType<Grid>(classic.FindName("FullScreenPreviewGrid"));
        Assert.Empty(classicPreviewGrid.ColumnDefinitions);
        var fullscreen = new ScreenshotFullscreenWindow(classicViewModel) { Resources = ReadAppResources() };
        var fullscreenContent = Assert.IsAssignableFrom<FrameworkElement>(fullscreen.Content);
        Layout(fullscreenContent, 800, 500);
        Assert.NotNull(fullscreen.FindName("ScreenshotDock"));
        foreach (var newTheme in new[] { false, true })
        {
            PdaThemeSelector.UseNewTheme = newTheme;
            var pda = new PdaScreenshotsView { Resources = ReadAppResources(), DataContext = pdaViewModel };
            Layout(pda, 800, 500);
            Assert.Contains(Descendants<ScrollViewer>(pda), ScreenshotViewportBehavior.GetEnabled);
            Assert.NotNull(pda.FindName("ScreenshotDock"));
            var pdaPreviewGrid = Assert.IsType<Grid>(pda.FindName("FullScreenPreviewGrid"));
            Assert.Empty(pdaPreviewGrid.ColumnDefinitions);

            var pdaFullscreen = new ScreenshotFullscreenWindow(pdaViewModel, usePdaTheme: true);
            var pdaFullscreenContent = Assert.IsAssignableFrom<FrameworkElement>(pdaFullscreen.Content);
            Layout(pdaFullscreenContent, 800, 500);
            var pdaDock = Assert.IsType<Border>(pdaFullscreen.FindName("ScreenshotDock"));
            var expectedDockBrush = Assert.IsType<SolidColorBrush>(pdaFullscreen.FindResource("ScreenshotDockBackgroundBrush"));
            Assert.Equal(expectedDockBrush.Color, Assert.IsType<SolidColorBrush>(pdaDock.Background).Color);
            var expectedHoverColor = newTheme ? Color.FromRgb(0x29, 0x2B, 0x27) : Color.FromRgb(0x24, 0x30, 0x3D);
            Assert.Equal(expectedHoverColor, Assert.IsType<SolidColorBrush>(pdaFullscreen.FindResource("PanelHoverBrush")).Color);
        }
    }

    private static void ClassicGlassHeaderAndOverviewRender()
    {
        var resources = ReadAppResources();
        var root = new Grid
        {
            Width = 1280,
            Height = 720,
            Background = (Brush)resources["WindowBackgroundBrush"],
            Resources = resources
        };
        var outer = new Grid { Margin = new Thickness(14) };
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(250) });
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var leftBorder = new Border
        {
            Background = (Brush)resources["PanelBrush"],
            BorderBrush = (Brush)resources["ClassicSurfaceBorderBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true
        };
        var left = new Grid();
        left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        left.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var brand = new LauncherBrand();
        var profile = new ModProfile
        {
            Name = "OP LSC",
            GameInstallPath = @"E:\Games\OP-2.2",
            ExecutableRelativePath = @"bin\XR_3DA.exe"
        };
        var sidebar = new ProfileSidebarView
        {
            ShowOuterBorder = false,
            DataContext = new PreviewSidebarContext
            {
                Profiles =
                [
                    new ModProfile { Name = "ОЛР ОГСР" },
                    profile,
                    new ModProfile { Name = "Voices Of The Zone" },
                    new ModProfile { Name = "OP LSC — copy" },
                    new ModProfile { Name = "OP LSC — copy (2)" },
                    new ModProfile { Name = "OP LSC — copy (3)" },
                    new ModProfile { Name = "OP LSC — copy (4)" },
                    new ModProfile { Name = "OP LSC — copy (5)" },
                    new ModProfile { Name = "OP LSC — copy (6)" },
                    new ModProfile { Name = "OP LSC — copy (7)" },
                    new ModProfile { Name = "OP LSC — copy (8)" },
                    new ModProfile { Name = "OP LSC — copy (9)" },
                    new ModProfile { Name = "OP LSC — copy (10)" }
                ],
                SelectedProfile = profile
            }
        };
        Grid.SetRow(sidebar, 1);
        left.Children.Add(brand);
        left.Children.Add(sidebar);
        leftBorder.Child = left;
        outer.Children.Add(leftBorder);

        var rightBorder = new Border
        {
            Background = (Brush)resources["PanelBrush"],
            BorderBrush = (Brush)resources["ClassicSurfaceBorderBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true
        };
        Grid.SetColumn(rightBorder, 2);

        var surface = new Grid();
        NameScope.SetNameScope(surface, new NameScope());
        var backdrop = new Border
        {
            Name = "ClassicBackdropSource",
            Background = (Brush)resources["PanelBrush"],
            CornerRadius = new CornerRadius(7.5),
            IsHitTestVisible = false
        };
        var bannerImage = new BitmapImage(new Uri("pack://application:,,,/CORDON;component/Resources/ClassicCheckpoint.png", UriKind.Absolute));
        var banner = new Border
        {
            Height = 285,
            VerticalAlignment = VerticalAlignment.Top,
            CornerRadius = new CornerRadius(7.5, 7.5, 0, 0),
            Background = new ImageBrush(bannerImage) { Stretch = Stretch.UniformToFill, AlignmentY = AlignmentY.Center },
            OpacityMask = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new(Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF), 0),
                    new(Color.FromArgb(0xD9, 0xFF, 0xFF, 0xFF), 0.52),
                    new(Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF), 0.80),
                    new(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1)
                },
                new Point(0, 0),
                new Point(0, 1))
        };
        backdrop.Child = banner;
        surface.RegisterName("ClassicBackdropSource", backdrop);
        surface.Children.Add(backdrop);

        var rightContent = new Grid
        {
            Margin = new Thickness(14),
            DataContext = new
            {
                SelectedProfile = profile,
                IsGameValid = true,
                ValidationSummary = "Ready to launch."
            }
        };
        rightContent.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rightContent.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var header = new ProfileHeaderView { Margin = new Thickness(0, 2, 0, 16) };
        var dockedCard = new Border
        {
            BorderBrush = (Brush)resources["ClassicGlassCardRimBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            SnapsToDevicePixels = true
        };
        var dockedGrid = new Grid();
        dockedGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        dockedGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var overview = new ClassicProfileOverviewBar();
        var modListPlaceholder = new Border
        {
            Background = (Brush)resources["FieldBackgroundBrush"],
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0, 0, 7, 7)
        };
        Grid.SetRow(modListPlaceholder, 1);
        dockedGrid.Children.Add(overview);
        dockedGrid.Children.Add(modListPlaceholder);
        dockedCard.Child = dockedGrid;
        Grid.SetRow(dockedCard, 1);
        rightContent.Children.Add(header);
        rightContent.Children.Add(dockedCard);
        surface.Children.Add(rightContent);
        rightBorder.Child = surface;
        outer.Children.Add(rightBorder);
        root.Children.Add(outer);

        var actionsViewport = Assert.IsType<Border>(header.FindName("ProfileActionsViewport"));
        var actionsCapsule = Assert.IsType<Border>(header.FindName("ProfileActions"));
        actionsCapsule.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        actionsViewport.Width = Math.Ceiling(actionsCapsule.DesiredSize.Width);
        actionsViewport.Opacity = 1;
        actionsViewport.IsHitTestVisible = true;

        Layout(root, 1280, 720);
        Layout(root, 1280, 720);
        SavePreview(root, "classic-glass");

        var capsuleHost = Assert.IsType<Grid>(actionsCapsule.Child);
        Assert.Equal("ClassicBackdropSource", GlassBackdropBehavior.GetSourceName(capsuleHost));
        Assert.Equal(5, Descendants<Button>(actionsCapsule).Count());
        var toggle = Assert.IsType<System.Windows.Controls.Primitives.ToggleButton>(header.FindName("ProfileActionsToggle"));
        var toggleChrome = Assert.IsType<Border>(toggle.Template.FindName("Chrome", toggle));
        var toggleGlass = Assert.IsType<Grid>(toggle.Template.FindName("GlassSurface", toggle));
        Assert.Same(Brushes.Transparent, toggleChrome.Background);
        Assert.Same(Brushes.Transparent, toggleChrome.BorderBrush);
        Assert.Equal(Visibility.Collapsed, toggleGlass.Visibility);
        Assert.Equal("ClassicBackdropSource", GlassBackdropBehavior.GetSourceName(toggleGlass));

        var rendered = new RenderTargetBitmap(1280, 720, 96, 96, PixelFormats.Pbgra32);
        rendered.Render(root);
        var windowColor = Assert.IsType<SolidColorBrush>(resources["WindowBackgroundBrush"]).Color;
        var stride = rendered.PixelWidth * 4;
        var pixels = new byte[stride * rendered.PixelHeight];
        rendered.CopyPixels(pixels, stride, 0);
        foreach (var (x, y) in new[] { (15, 15), (262, 15), (275, 15), (1264, 15), (275, 704), (1264, 704) })
        {
            var offset = (y * stride) + (x * 4);
            Assert.Equal(windowColor, Color.FromRgb(pixels[offset + 2], pixels[offset + 1], pixels[offset]));
        }

        Assert.NotNull(overview.FindName("DockedOverviewGlassBar"));
        Assert.NotNull(sidebar.FindName("ModCatalogButton"));
    }

    private static void GlassBackdropsDoNotLeakWhenUnloaded()
    {
        var (glassHostRef, popupHostRef) = CreateDetachedGlassHosts();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(glassHostRef.IsAlive);
        Assert.False(popupHostRef.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference GlassHost, WeakReference PopupHost) CreateDetachedGlassHosts()
    {
        var glassHost = new Grid();
        GlassBackdropBehavior.SetSourceName(glassHost, "ClassicBackdropSource");
        var popupHost = new Grid();
        PopupGlassBackdropBehavior.SetIsEnabled(popupHost, true);
        return (new WeakReference(glassHost), new WeakReference(popupHost));
    }

    private static void ConflictExplorerAndModPanelApplyThemeStylesCorrectly()
    {
        var classicConflicts = new ConflictExplorerContentView { UsePdaTheme = false };
        Layout(classicConflicts, 900, 600);
        var classicSearchBox = Assert.IsType<TextBox>(classicConflicts.FindName("FinalFilesSearchBox"));
        Assert.Same(classicConflicts.FindResource("ClassicTextBoxStyle"), classicSearchBox.Style);
        var classicCardBorder = Assert.Single(
            Descendants<Border>(classicConflicts),
            border => Grid.GetRow(border) == 2 && border.Parent is Grid);
        Assert.Equal(new Thickness(12), classicCardBorder.Padding);
        Assert.Same(classicConflicts.FindResource("PanelBrush"), classicCardBorder.Background);

        foreach (var newTheme in new[] { false, true })
        {
            PdaThemeSelector.UseNewTheme = newTheme;
            var pdaConflicts = new ConflictExplorerContentView { UsePdaTheme = true };
            Layout(pdaConflicts, 900, 600);
            var pdaSearchBox = Assert.IsType<TextBox>(pdaConflicts.FindName("FinalFilesSearchBox"));
            Assert.Equal(DependencyProperty.UnsetValue, pdaSearchBox.ReadLocalValue(FrameworkElement.StyleProperty));
            var pdaCardBorder = Assert.Single(
                Descendants<Border>(pdaConflicts),
                border => Grid.GetRow(border) == 2 && border.Parent is Grid);
            Assert.Equal(new Thickness(10), pdaCardBorder.Padding);
            Assert.Same(pdaConflicts.FindResource("FieldBackgroundBrush"), pdaCardBorder.Background);
        }

        PdaThemeSelector.UseNewTheme = false;
        var dockedModPanel = new ModPanelView { UseDockedHeader = true };
        Layout(dockedModPanel, 900, 600);
        var dockedBorder = Assert.Single(
            Descendants<Border>(dockedModPanel),
            border => Grid.GetRow(border) == 1 && border.Parent is Grid rootGrid && ReferenceEquals(rootGrid, dockedModPanel.Content));
        Assert.Equal(new Thickness(12, 10, 12, 10), dockedBorder.Padding);

        foreach (var newTheme in new[] { false, true })
        {
            PdaThemeSelector.UseNewTheme = newTheme;
            var pdaShell = new PdaMainView { DataContext = new { UseNewPdaInterface = newTheme, HasProfiles = true } };
            Layout(pdaShell, newTheme ? 1304 : 1200, newTheme ? 777 : 823);
            var pdaModPanel = Assert.Single(Descendants<ModPanelView>(pdaShell));
            Assert.True(pdaModPanel.UseDockedHeader);
            Assert.True(pdaModPanel.UsePdaTheme);
            var pdaGridView = Assert.IsType<GridView>(pdaModPanel.FindName("ModsGridView"));
            Assert.Same(pdaModPanel.FindResource("PdaGridViewColumnHeaderStyle"), pdaGridView.ColumnHeaderContainerStyle);
            Assert.Same(pdaModPanel.FindResource("PdaGridViewColumnHeaderLeftStyle"), pdaGridView.Columns[2].HeaderContainerStyle);
            Assert.Same(pdaModPanel.FindResource("PdaGridViewColumnHeaderLastLeftStyle"), pdaGridView.Columns[3].HeaderContainerStyle);
            var modColumnHeader = Descendants<GridViewColumnHeader>(pdaModPanel).First(header => header.ActualHeight > 0 && Equals(header.Content, Strings.Common_Mod));
            Assert.Equal(Brushes.Transparent, modColumnHeader.Background);
            Assert.Equal(HorizontalAlignment.Left, modColumnHeader.HorizontalContentAlignment);
            var folderColumnHeader = Descendants<GridViewColumnHeader>(pdaModPanel).First(header => header.ActualHeight > 0 && Equals(header.Content, Strings.Common_Folder));
            Assert.Equal("LastColumn", folderColumnHeader.Tag);

            var profileTab = Assert.IsType<Button>(pdaShell.FindName("ProfileTopTabButton"));
            var logTab = Assert.IsType<Button>(pdaShell.FindName("LogTopTabButton"));
            var led = Assert.IsType<Border>(pdaShell.FindName("ProfileReadinessLed"));
            var searchAdornments = Assert.IsType<StackPanel>(pdaModPanel.FindName("PdaSearchAdornments"));
            Assert.Equal("Active", profileTab.Tag);
            Assert.Equal(Visibility.Visible, searchAdornments.Visibility);

            pdaShell.ShowPage(new PdaLogView(), Strings.Log_Title);
            Assert.Null(profileTab.Tag);
            Assert.Equal("Active", logTab.Tag);
            Assert.Equal(Visibility.Collapsed, led.Visibility);
            Assert.True(pdaShell.HandleEscape());
            Assert.Equal("Active", profileTab.Tag);
            Assert.Null(logTab.Tag);
        }

        var classicAdornments = Assert.IsType<StackPanel>(dockedModPanel.FindName("PdaSearchAdornments"));
        Assert.Equal(Visibility.Collapsed, classicAdornments.Visibility);
        PdaThemeSelector.UseNewTheme = false;
    }

    private static void ClassicDialogButtonsUseGlassStylesWithoutAffectingPda()
    {
        static void AssertDarkGlass(Button button)
        {
            button.ApplyTemplate();
            var chrome = Assert.IsType<Border>(button.Template.FindName("Chrome", button));
            Assert.IsType<LinearGradientBrush>(chrome.Background);
            Assert.IsType<LinearGradientBrush>(chrome.BorderBrush);
            Assert.Equal(new CornerRadius(7), chrome.CornerRadius);
        }

        static void AssertAmberGlass(Button button, double expectedCornerRadius = 8)
        {
            button.ApplyTemplate();
            var chrome = Assert.IsType<Border>(button.Template.FindName("Chrome", button));
            var glassTint = Assert.IsType<Border>(button.Template.FindName("GlassTint", button));
            Assert.IsType<LinearGradientBrush>(glassTint.Background);
            Assert.IsType<LinearGradientBrush>(chrome.BorderBrush);
            Assert.Equal(new CornerRadius(expectedCornerRadius), chrome.CornerRadius);
            Assert.Equal(Color.FromRgb(0xFF, 0xFD, 0xF5), Assert.IsType<SolidColorBrush>(button.Foreground).Color);
        }

        // 1. MO2 import (ClassicUI)
        var mo2Vm = new Mo2ImportViewModel(_ => Task.FromResult(true));
        var mo2Window = new Mo2ImportWindow(mo2Vm);
        try
        {
            var mo2Content = (FrameworkElement)mo2Window.Content;
            mo2Window.Content = null;
            mo2Content.DataContext = mo2Vm;
            var mo2Host = new Border
            {
                Resources = mo2Window.Resources,
                Background = (Brush)Application.Current.FindResource("WindowBackgroundBrush"),
                Child = mo2Content
            };
            Layout(mo2Host, 940, 640);
            SavePreview(mo2Host, "classic-mo2-import");
            var mo2Cancel = Assert.Single(Descendants<Button>(mo2Content), b => Equals(b.Content, Strings.Common_Cancel));
            var mo2Preview = Assert.Single(Descendants<Button>(mo2Content), b => Equals(b.Content, Strings.Mo2_Preview));
            var mo2SourceFolder = Assert.Single(Descendants<Button>(mo2Content), b => Equals(b.Content, Strings.Mo2_SourceFolder));
            AssertDarkGlass(mo2Cancel);
            AssertDarkGlass(mo2SourceFolder);
            AssertAmberGlass(mo2Preview);
        }
        finally
        {
            mo2Window.Close();
        }

        // 2. Profile import (.stalkerprofile) Classic vs PDA
        var importProfile = new ModProfile { Name = "Imported", GameInstallPath = @"C:\Game" };
        using (var importVm = new ProfileImportViewModel(importProfile, _ => Task.FromResult(true)))
        {
            var classicImport = new ProfileImportContentView(usePdaTheme: false) { DataContext = importVm };
            var classicImportHost = new Border { Background = (Brush)Application.Current.FindResource("WindowBackgroundBrush"), Child = classicImport };
            Layout(classicImportHost, 940, 640);
            SavePreview(classicImportHost, "classic-profile-import");
            AssertDarkGlass(Assert.IsType<Button>(classicImport.FindName("CancelButton")));
            AssertAmberGlass(Assert.IsType<Button>(classicImport.FindName("ImportButton")));

            foreach (var useNewTheme in new[] { false, true })
            {
                PdaThemeSelector.UseNewTheme = useNewTheme;
                var pdaImport = new ProfileImportContentView(usePdaTheme: true) { DataContext = importVm };
                Layout(pdaImport, 908, 521);
                AssertDarkGlass(Assert.IsType<Button>(pdaImport.FindName("CancelButton")));
                AssertAmberGlass(Assert.IsType<Button>(pdaImport.FindName("ImportButton")));
            }
        }

        // 3. Profile health window (ClassicUI)
        var healthRoot = Path.Combine(Path.GetTempPath(), "CordonHealthUiTest", Guid.NewGuid().ToString("N"));
        try
        {
            var healthPaths = new AppPaths(healthRoot, Path.Combine(healthRoot, "workspaces"), false);
            var healthBuilder = new WorkspaceBuilder(healthPaths);
            var healthWorkspaceManager = new WorkspaceManagementService(healthBuilder);
            var healthProfileManager = new ProfileManager(healthPaths, healthBuilder);
            var healthProfile = new ModProfile { Name = "Test Profile" };
            using var healthVm = new ProfileHealthViewModel(
                healthProfile,
                new ProfileHealthService(healthProfileManager),
                new DialogService(),
                healthWorkspaceManager,
                () => Task.CompletedTask);
            var healthWindow = new ProfileHealthWindow(healthVm);
            try
            {
                var healthContent = (FrameworkElement)healthWindow.Content;
                healthWindow.Content = null;
                healthContent.DataContext = healthVm;
                var healthHost = new Border
                {
                    Resources = healthWindow.Resources,
                    Background = (Brush)Application.Current.FindResource("WindowBackgroundBrush"),
                    Child = healthContent
                };
                Layout(healthHost, 960, 650);
                SavePreview(healthHost, "classic-profile-health");
                var refreshButton = Assert.Single(Descendants<Button>(healthContent), b => ReferenceEquals(b.Command, healthVm.RefreshCommand));
                var copyReportButton = Assert.Single(Descendants<Button>(healthContent), b => ReferenceEquals(b.Command, healthVm.CopyReportCommand));
                AssertDarkGlass(refreshButton);
                AssertAmberGlass(copyReportButton);
            }
            finally
            {
                healthWindow.Close();
            }
        }
        finally
        {
            if (Directory.Exists(healthRoot)) Directory.Delete(healthRoot, recursive: true);
        }

        // 4. Saves view (ClassicUI vs PDA)
        var savesRoot = Path.Combine(Path.GetTempPath(), "CordonSavesUiTest", Guid.NewGuid().ToString("N"));
        try
        {
            var savesDir = Directory.CreateDirectory(Path.Combine(savesRoot, "savedgames")).FullName;
            File.WriteAllText(Path.Combine(savesDir, "quicksave.scop"), "save");
            var savesProfile = new ModProfile { Name = "Saves Test", WorkspacePath = savesRoot };

            var classicSaves = new SavesView(savesProfile, canLaunch: true, usePdaTheme: false);
            var classicSavesList = Assert.IsType<ListBox>(classicSaves.FindName("SavesList"));
            classicSavesList.ItemsSource = new[]
            {
                new { Name = "quicksave", FilePath = Path.Combine(savesDir, "quicksave.scop"), Thumbnail = (BitmapSource?)null, CanLaunch = true }
            };
            classicSavesList.Visibility = Visibility.Visible;
            var classicSavesHost = new Border { Background = (Brush)Application.Current.FindResource("WindowBackgroundBrush"), Child = classicSaves };
            Layout(classicSavesHost, 540, 260);
            var classicLaunchButton = Assert.Single(Descendants<Button>(classicSavesList), b => b.Name == "LaunchButton");
            classicLaunchButton.Opacity = 1;
            classicLaunchButton.RenderTransform = new TranslateTransform(0, 0);
            Layout(classicSavesHost, 540, 260);
            SavePreview(classicSavesHost, "classic-saves");
            AssertAmberGlass(classicLaunchButton, expectedCornerRadius: 7);
            var classicPlayPath = Assert.Single(Descendants<System.Windows.Shapes.Path>(classicLaunchButton));
            Assert.Equal(Color.FromRgb(0xFF, 0xFD, 0xF5), Assert.IsType<SolidColorBrush>(classicPlayPath.Fill).Color);
            AssertAmberGlass(Assert.IsType<Button>(classicSaves.FindName("OpenGameButton")));

            foreach (var useNewTheme in new[] { false, true })
            {
                PdaThemeSelector.UseNewTheme = useNewTheme;
                var pdaSaves = new SavesView(savesProfile, canLaunch: true, usePdaTheme: true);
                var pdaSavesList = Assert.IsType<ListBox>(pdaSaves.FindName("SavesList"));
                pdaSavesList.ItemsSource = new[]
                {
                    new { Name = "quicksave", FilePath = Path.Combine(savesDir, "quicksave.scop"), Thumbnail = (BitmapSource?)null, CanLaunch = true }
                };
                pdaSavesList.Visibility = Visibility.Visible;
                Layout(pdaSaves, 540, 260);
                var pdaLaunchButton = Assert.Single(Descendants<Button>(pdaSavesList), b => b.Name == "LaunchButton");
                AssertAmberGlass(pdaLaunchButton, expectedCornerRadius: 7);
                var pdaPlayPath = Assert.Single(Descendants<System.Windows.Shapes.Path>(pdaLaunchButton));
                Assert.Equal(Color.FromRgb(0xFF, 0xFD, 0xF5), Assert.IsType<SolidColorBrush>(pdaPlayPath.Fill).Color);
                AssertAmberGlass(Assert.IsType<Button>(pdaSaves.FindName("OpenGameButton")));
            }
        }
        finally
        {
            if (Directory.Exists(savesRoot)) Directory.Delete(savesRoot, recursive: true);
        }

        // 5. Profile settings (ClassicUI)
        var profileSettingsVm = new ProfileSettingsViewModel(
            new ModProfile { Name = "Test Profile" },
            new DialogService(),
            () => Task.CompletedTask,
            _ => null,
            () => null,
            _ => false,
            usvfsAvailable: true);
        var profileSettingsWindow = new ProfileSettingsWindow(profileSettingsVm);
        try
        {
            var settingsContent = (FrameworkElement)profileSettingsWindow.Content;
            profileSettingsWindow.Content = null;
            settingsContent.DataContext = profileSettingsVm;
            var settingsHost = new Border
            {
                Resources = profileSettingsWindow.Resources,
                Background = (Brush)Application.Current.FindResource("WindowBackgroundBrush"),
                Child = settingsContent
            };
            var profileSettingsTabs = Assert.IsType<TabControl>(profileSettingsWindow.FindName("SettingsTabs"));
            profileSettingsTabs.SelectedIndex = 1;
            Layout(settingsHost, 920, 680);
            SavePreview(settingsHost, "classic-profile-settings");
            var applyButton = Assert.Single(Descendants<Button>(settingsContent), b => Equals(b.Content, Strings.SettingsProfile_Apply));
            var saveCloseButton = Assert.Single(Descendants<Button>(settingsContent), b => Equals(b.Content, Strings.SettingsProfile_SaveClose));
            var browseExeButton = Assert.Single(Descendants<Button>(settingsContent), b => ReferenceEquals(b.Command, profileSettingsVm.BrowseExecutableCommand));
            AssertDarkGlass(applyButton);
            AssertDarkGlass(browseExeButton);
            AssertAmberGlass(saveCloseButton);
            profileSettingsTabs.SelectedIndex = 2;
            Layout(settingsHost, 920, 680);
            SavePreview(settingsHost, "classic-profile-settings-data");
            var browseModsButton = Assert.Single(Descendants<Button>(settingsContent), b => ReferenceEquals(b.Command, profileSettingsVm.BrowseModInstallPathCommand));
            var defaultModsButton = Assert.Single(Descendants<Button>(settingsContent), b => ReferenceEquals(b.Command, profileSettingsVm.ResetModInstallPathCommand));
            Assert.Equal(browseModsButton.ActualHeight, defaultModsButton.ActualHeight, 0.5);
        }
        finally
        {
            profileSettingsWindow.Close();
        }

        // 6. Launcher settings Classic vs PDA / PDA 2
        var launcherSettingsVm = new LauncherSettingsViewModel(
            LauncherPreferences.Default,
            Path.GetTempPath(),
            _ => Task.CompletedTask,
            new DialogService(),
            () => Task.FromResult(new LauncherUpdateResult("1.0", "1.0", string.Empty, false)));
        var classicLauncherSettings = new LauncherSettingsView { DataContext = launcherSettingsVm };
        var classicLauncherHost = new Border { Background = (Brush)Application.Current.FindResource("WindowBackgroundBrush"), Child = classicLauncherSettings };
        Layout(classicLauncherHost, 760, 500);
        SavePreview(classicLauncherHost, "classic-launcher-settings");
        AssertDarkGlass(Assert.Single(Descendants<Button>(classicLauncherSettings), b => Equals(b.Content, Strings.Common_Cancel)));
        AssertAmberGlass(Assert.Single(Descendants<Button>(classicLauncherSettings), b => Equals(b.Content, Strings.Common_Save)));

        foreach (var useNewTheme in new[] { false, true })
        {
            PdaThemeSelector.UseNewTheme = useNewTheme;
            var pdaShell = new PdaMainView { DataContext = new { UseNewPdaInterface = useNewTheme } };
            var pdaLauncherSettings = new LauncherSettingsView { DataContext = launcherSettingsVm };
            pdaShell.ShowPage(pdaLauncherSettings, Strings.Settings_Title);
            Layout(pdaShell, 1200, 823);
            AssertDarkGlass(Assert.Single(Descendants<Button>(pdaLauncherSettings), b => Equals(b.Content, Strings.Common_Cancel)));
            AssertAmberGlass(Assert.Single(Descendants<Button>(pdaLauncherSettings), b => Equals(b.Content, Strings.Common_Save)));

            // Highlighted PDA shell chrome tabs & navigation buttons stay untouched (Path templates).
            var topTab = Assert.IsType<Button>(pdaShell.FindName("ProfileTopTabButton"));
            topTab.ApplyTemplate();
            Assert.IsType<System.Windows.Shapes.Path>(topTab.Template.FindName("Chrome", topTab));
            var navButton = Assert.IsType<Button>(pdaShell.FindName("ProfilesButton"));
            navButton.ApplyTemplate();
            Assert.IsType<System.Windows.Shapes.Path>(navButton.Template.FindName("Chrome", navButton));
        }

        // 7. Conflict explorer, ModPanel, FOMOD, StorageMigration, ModCatalog
        PdaThemeSelector.UseNewTheme = false;
        var classicConflicts = new ConflictExplorerContentView { UsePdaTheme = false };
        Layout(classicConflicts, 900, 600);
        AssertDarkGlass(Assert.Single(Descendants<Button>(classicConflicts), b => Equals(b.Content, Strings.Common_Refresh)));

        var pdaConflicts = new ConflictExplorerContentView { UsePdaTheme = true };
        Layout(pdaConflicts, 900, 600);
        AssertDarkGlass(Assert.Single(Descendants<Button>(pdaConflicts), b => Equals(b.Content, Strings.Common_Refresh)));

        var classicModPanel = new ModPanelView { UsePdaTheme = false };
        Layout(classicModPanel, 900, 600);
        AssertDarkGlass(Assert.IsType<Button>(classicModPanel.FindName("ModConflictsButton")));

        var pdaModPanel = new ModPanelView { UsePdaTheme = true };
        Layout(pdaModPanel, 900, 600);
        AssertDarkGlass(Assert.IsType<Button>(pdaModPanel.FindName("ModConflictsButton")));

        using (var wizard = CreateWizard())
        {
            var classicFomod = new FomodInstallerContentView { DataContext = wizard, UsePdaTheme = false };
            Layout(classicFomod, 880, 560);
            AssertAmberGlass(Assert.IsType<Button>(classicFomod.FindName("NextButton")));

            var pdaFomod = new FomodInstallerContentView { DataContext = wizard, UsePdaTheme = true };
            Layout(pdaFomod, 880, 560);
            AssertAmberGlass(Assert.IsType<Button>(pdaFomod.FindName("NextButton")));
        }

        var migrationWindow = new StorageMigrationWindow("dest", "src");
        try
        {
            Layout((FrameworkElement)migrationWindow.Content, 700, 620);
            AssertAmberGlass(Assert.IsType<Button>(migrationWindow.ContentView.FindName("ProfilesOnlyButton")));
            AssertDarkGlass(Assert.IsType<Button>(migrationWindow.ContentView.FindName("DeclineButton")));
        }
        finally
        {
            migrationWindow.Close();
        }

        var pdaMigrationShell = new PdaMainView { DataContext = new { UseNewPdaInterface = false } };
        var pdaMigration = new StorageMigrationView("dest", "src");
        pdaMigrationShell.ShowPage(pdaMigration, Strings.Settings_MigrationWizard);
        Layout(pdaMigrationShell, 1200, 823);
        AssertAmberGlass(Assert.IsType<Button>(pdaMigration.FindName("ProfilesOnlyButton")));
        AssertDarkGlass(Assert.IsType<Button>(pdaMigration.FindName("DeclineButton")));

        using var catalogService = new ApProCatalogService();
        using var catalogVm = new ModCatalogViewModel(catalogService);
        var catalogWindow = new ModCatalogWindow(catalogVm);
        try
        {
            var socButton = Assert.IsType<Button>(catalogWindow.FindName("ShadowOfChernobylButton"));
            socButton.Tag = "Selected";
            var catalogContent = (FrameworkElement)catalogWindow.Content;
            catalogWindow.Content = null;
            catalogContent.DataContext = catalogVm;
            var catalogHost = new Border
            {
                Resources = catalogWindow.Resources,
                Background = (Brush)Application.Current.FindResource("WindowBackgroundBrush"),
                Child = catalogContent
            };
            Layout(catalogHost, 1060, 720);
            SavePreview(catalogHost, "classic-mod-catalog");
            socButton.ApplyTemplate();
            var activeTint = Assert.IsType<Border>(socButton.Template.FindName("ActiveGlassTint", socButton));
            Assert.Equal(Visibility.Visible, activeTint.Visibility);
            Assert.Equal(Color.FromRgb(0xFF, 0xFD, 0xF5), Assert.IsType<SolidColorBrush>(socButton.Foreground).Color);
        }
        finally
        {
            catalogWindow.Close();
        }

        foreach (var useNewTheme in new[] { false, true })
        {
            PdaThemeSelector.UseNewTheme = useNewTheme;
            var pdaCatalog = new PdaModCatalogView { DataContext = catalogVm };
            var pdaSocButton = Assert.IsType<Button>(pdaCatalog.FindName("ShadowOfChernobylButton"));
            pdaSocButton.Tag = "Selected";
            Layout(pdaCatalog, 908, 521);
            pdaSocButton.ApplyTemplate();
            var pdaActiveTint = Assert.IsType<System.Windows.Shapes.Path>(pdaSocButton.Template.FindName("ActiveGlassTint", pdaSocButton));
            Assert.Equal(Visibility.Visible, pdaActiveTint.Visibility);
            Assert.Equal(Color.FromRgb(0xFF, 0xFD, 0xF5), Assert.IsType<SolidColorBrush>(pdaSocButton.Foreground).Color);
        }

        PdaThemeSelector.UseNewTheme = false;
    }

    private sealed class PreviewSidebarContext
    {
        public bool HasProfiles => Profiles.Length > 0;
        public ModProfile[] Profiles { get; init; } = [];
        public ModProfile? SelectedProfile { get; set; }
        public object ActivityLog { get; } = new { ToggleText = "Show log" };
    }

    private static void StorageMigrationWindowRenders()
    {
        var window = new StorageMigrationWindow(@"D:\CORDON\Data\CordonModLauncher",
            string.Join(Environment.NewLine, @"C:\Users\Player\AppData\Roaming\StalkerModLauncher", @"D:\StalkerModLauncher\Mods", @"D:\StalkerModLauncher\Workspaces", @"E:\StalkerModLauncher\Mods"));
        try
        {
            Assert.Equal(Visibility.Collapsed, Assert.IsType<TextBlock>(window.ContentView.FindName("MigrationStatus")).Visibility);
            var content = Assert.IsType<Grid>(window.ContentView.Content);
            content.Measure(new Size(668, 550));
            content.Arrange(new Rect(0, 0, 668, 550));
            content.UpdateLayout();
            Assert.Equal(@"D:\CORDON\Data\CordonModLauncher", Assert.IsType<TextBlock>(window.ContentView.FindName("DestinationText")).Text);
            Assert.Contains(@"E:\StalkerModLauncher\Mods", Assert.IsType<TextBlock>(window.ContentView.FindName("SourcesText")).Text);
            var bitmap = new RenderTargetBitmap(668, 550, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(content);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.Combine(Path.GetTempPath(), "Cordon-storage-migration-preview.png"));
            encoder.Save(stream);
            window.Dispatcher.BeginInvoke(new Action(() =>
                Assert.IsType<Button>(window.ContentView.FindName("ProfilesOnlyButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
            Assert.True(window.ShowDialog());
            var decline = new StorageMigrationWindow("destination", "sources");
            decline.Dispatcher.BeginInvoke(new Action(() =>
                Assert.IsType<Button>(decline.ContentView.FindName("DeclineButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
            Assert.False(decline.ShowDialog());
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var busy = new StorageMigrationWindow("destination", "sources", progress =>
            {
                progress.Report((0.4, "fixture.dat"));
                return completion.Task;
            });
            busy.Dispatcher.BeginInvoke(new Action(() =>
            {
                Assert.IsType<Button>(busy.ContentView.FindName("ProfilesOnlyButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                busy.Dispatcher.BeginInvoke(new Action(() =>
                {
                    Assert.False(Assert.IsType<ProgressBar>(busy.ContentView.FindName("MigrationProgressBar")).IsIndeterminate);
                    Assert.Equal(0.4, Assert.IsType<ProgressBar>(busy.ContentView.FindName("MigrationProgressBar")).Value);
                    var bar = Assert.IsType<ProgressBar>(busy.ContentView.FindName("MigrationProgressBar"));
                    bar.UpdateLayout();
                    var indicator = Assert.IsType<Border>(bar.Template.FindName("PART_Indicator", bar));
                    Assert.InRange(indicator.ActualWidth, 1, bar.ActualWidth - 1);
                    Assert.False(Assert.IsType<Button>(busy.ContentView.FindName("DeclineButton")).IsEnabled);
                    Assert.Equal(Visibility.Visible, Assert.IsType<TextBlock>(busy.ContentView.FindName("MigrationStatus")).Visibility);
                    Assert.Contains("fixture.dat", Assert.IsType<TextBlock>(busy.ContentView.FindName("MigrationStatus")).Text);
                    busy.Close();
                    Assert.True(busy.IsVisible);
                    completion.SetResult();
                }));
            }));
            Assert.True(busy.ShowDialog());
            var attempts = 0;
            var errors = new TestDialogs();
            var retry = new StorageMigrationWindow("destination", "sources", _ =>
                ++attempts == 1 ? Task.FromException(new IOException("fixture failure")) : Task.CompletedTask, errors);
            retry.Dispatcher.BeginInvoke(new Action(() =>
            {
                var button = Assert.IsType<Button>(retry.ContentView.FindName("ProfilesOnlyButton"));
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(button.IsEnabled);
                Assert.Contains("fixture failure", errors.Error);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }));
            Assert.True(retry.ShowDialog());
            Assert.Equal(2, attempts);
        }
        finally { window.Close(); }
    }

    private static async Task StorageMigrationPageBlocksNavigationDuringTransferAsync()
    {
        var copying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shell = new PdaMainView { Resources = ReadAppResources() };
        var page = new StorageMigrationView("destination", "sources", _ => copying.Task);
        page.Completed += (_, _) => completed.TrySetResult();
        shell.ShowPage(page, Strings.Settings_MigrationWizard, lifetime: page);
        Assert.IsType<Button>(page.FindName("ProfilesOnlyButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(shell.IsMigrationActive);
        Assert.IsType<Button>(shell.FindName("ProfilesButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(Visibility.Collapsed, Assert.IsType<Border>(shell.FindName("ProfileDrawer")).Visibility);
        shell.ShowProfilePage();
        Assert.Same(page, shell.CurrentPage);
        shell.ShowPage(new Grid(), "other page");
        Assert.Same(page, shell.CurrentPage);
        copying.SetResult();
        await completed.Task;
        shell.ShowProfilePage();
        Assert.Null(shell.CurrentPage);
    }

    private static void ProfileCreationRendersAndNavigates(string theme)
    {
        PdaThemeSelector.UseNewTheme = theme == "pda-new";
        var root = Path.Combine(Path.GetTempPath(), "ProfileCreationUi", Guid.NewGuid().ToString("N"));
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        Directory.CreateDirectory(Path.Combine(game, "bin"));
        File.WriteAllText(Path.Combine(game, "bin", "xr_3da.exe"), "fixture");
        File.WriteAllText(Path.Combine(game, "fsgame.ltx"), "$app_data_root$ = true | false | $fs_root$ | appdata");
        var vm = new ProfileCreationViewModel { GamePath = game };
        var classic = theme == "classic" ? new ProfileCreationWindow(vm) : null;
        FrameworkElement view = classic is not null
            ? (FrameworkElement)classic.Content
            : new PdaProfileCreationView { DataContext = vm };
        if (classic is not null) { classic.Content = null; view.DataContext = vm; }
        var host = new Border { Resources = ReadAppResources(), Child = view };
        try
        {
            Layout(host, 720, 480);
            vm.NextCommand.Execute(null);
            Layout(host, 720, 480);
            var scan = Assert.Single(Descendants<Button>(view), button => ReferenceEquals(button.Command, vm.ScanModsCommand));
            Assert.Equal(Visibility.Visible, scan.Visibility);
            Assert.True(scan.IsEnabled);
            vm.NextCommand.Execute(null);
            Layout(host, 720, 480);
            Assert.True(vm.IsStepThree);
            Assert.True(vm.IsFinishVisible);
            Assert.Contains(Path.Combine(game, "fsgame.ltx"), vm.FsgameSourceDisplay);
            Assert.Contains(Descendants<TextBlock>(view), text => text.Text == vm.GameDataDescription);
            Assert.Contains(Descendants<TextBlock>(view), text => text.Text == vm.FsgameSourceDisplay);
            var browse = Assert.Single(Descendants<Button>(view), button => ReferenceEquals(button.Command, vm.BrowseFsgameCommand));
            var scroll = Assert.Single(Descendants<ScrollViewer>(view), item => item.Content is StackPanel panel && Descendants<Button>(panel).Contains(browse));
            scroll.ScrollToEnd();
            Layout(host, 720, 480);
            var bounds = browse.TransformToAncestor(host).TransformBounds(new Rect(browse.RenderSize));
            Assert.InRange(bounds.Bottom, 0, host.RenderSize.Height);
            var bitmap = new RenderTargetBitmap(720, 480, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(host);
            var shared = Assert.Single(Descendants<RadioButton>(view), radio => Equals(radio.Content, Strings.SettingsProfile_UserDataGame));
            shared.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, true);
            Assert.True(vm.UseBaseGameData);
            shared.ApplyTemplate();
            var inner = Assert.IsType<System.Windows.Shapes.Ellipse>(shared.Template.FindName(theme == "classic" ? "InnerCircle" : "Inner", shared));
            Assert.Equal(Visibility.Visible, inner.Visibility);
            Assert.Equal(Assert.IsType<SolidColorBrush>(shared.FindResource("AccentBrush")).Color, Assert.IsType<SolidColorBrush>(inner.Fill).Color);
            Assert.Equal(Path.Combine(game, "appdata"), vm.GameDataDescription);
            if (classic is null)
            {
                ModProfile? result = null;
                vm.Completed += (_, profile) => result = profile;
                vm.FinishCommand.Execute(null);
                Assert.True(Assert.IsType<ModProfile>(result).UseBaseGameData);
            }
        }
        finally
        {
            host.Child = null;
            classic?.Close();
            Directory.Delete(root, recursive: true);
        }
    }

    private static void ProfileSettingsSelectsWorkspace(string theme)
    {
        PdaThemeSelector.UseNewTheme = theme == "pda-new";
        var model = new ProfileSettingsViewModel(
            new ModProfile(), new DialogService(), () => Task.CompletedTask,
            _ => null, () => null, _ => false, usvfsAvailable: true);
        var classic = theme == "classic" ? new ProfileSettingsWindow(model) : null;
        var view = (FrameworkElement?)classic ?? new PdaProfileSettingsView { DataContext = model };
        var host = new Border { Resources = ReadAppResources() };
        if (classic is null)
        {
            host.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri(theme == "pda-new" ? "/CORDON;component/Themes/NewPdaTheme.xaml" : "/CORDON;component/Themes/PdaTheme.xaml", UriKind.Relative)
            });
            host.Child = view;
        }
        else
        {
            var content = (UIElement)classic.Content;
            classic.Content = null;
            host.Child = content;
            host.DataContext = model;
        }

        try
        {
            var tabs = Assert.IsType<TabControl>(view.FindName("SettingsTabs"));
            tabs.SelectedItem = Assert.Single(tabs.Items.OfType<TabItem>(), item => Equals(item.Header, Strings.SettingsProfile_LaunchTab));
            Layout(host, 900, 550);
            var selector = Assert.IsType<StackPanel>(view.FindName("LaunchModePanel"));
            var options = Assert.Single(selector.Children.OfType<WrapPanel>()).Children.OfType<RadioButton>().ToArray();
            Assert.Equal(2, options.Length);
            Assert.True(options[0].ActualWidth > 0);
            Assert.True(options[1].IsChecked);
            options[0].SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, true);
            Assert.True(model.UseLinkedWorkspace);
            Assert.False(options[1].IsChecked);
            model.IsStandalone = true;
            Assert.False(selector.IsEnabled);
        }
        finally
        {
            classic?.Close();
        }
    }

    private static async Task LauncherSettingsImportButtonRendersAndRunsAsync(string theme)
    {
        PdaThemeSelector.UseNewTheme = theme == "pda-new";
        var calls = 0;
        var downloads = 0;
        var settings = new LauncherSettingsViewModel(LauncherPreferences.Default, "test", _ => Task.CompletedTask,
            new DialogService(),
            checkForUpdates: () => Task.FromResult(new LauncherUpdateResult("1.0.0", "v1.5.5",
                "https://github.com/ITzSYUK/CORDON/releases/tag/v1.5.5", true)),
            downloadReleasePackage: (_, _) =>
            {
                downloads++;
                return Task.FromResult(@"C:\CORDON\CORDON-v1.5.5-win-x64.zip");
            },
            confirmInstall: _ => true,
            openMigrationWizard: () => calls++);
        var view = new LauncherSettingsView { DataContext = settings };
        var host = new Border { Resources = ReadAppResources() };
        PdaMainView? settingsShell = null;
        if (theme == "classic")
        {
            host.Child = view;
        }
        else
        {
            settingsShell = new PdaMainView { DataContext = new { UseNewPdaInterface = theme == "pda-new" } };
            settingsShell.ShowPage(view, Strings.Settings_Title);
            host.Child = settingsShell;
            Assert.Same(view, settingsShell.CurrentPage);
        }

        var width = settingsShell is null ? 760 : 1200;
        var height = settingsShell is null ? 500 : 823;
        Layout(host, width, height);
        var settingsTabs = Assert.IsType<TabControl>(view.FindName("SettingsTabs"));
        for (var index = 0; index < settingsTabs.Items.Count; index++)
        {
            settingsTabs.SelectedIndex = index;
            Layout(host, width, height);
            SavePreview(view, $"settings-{theme}-{index}");
        }

        var install = Assert.IsType<Button>(view.FindName("DownloadAndInstallButton"));
        Assert.Equal(Visibility.Collapsed, install.Visibility);
        settingsTabs.SelectedIndex = 1;
        await settings.CheckForUpdatesAsync();
        settingsTabs.SelectedIndex = 3;
        Layout(host, width, height);
        Assert.Equal(Visibility.Visible, install.Visibility);
        Assert.Equal(Strings.Settings_DownloadAndInstall, install.Content);
        Assert.Same(settings.DownloadAndInstallCommand, install.Command);
        Assert.Single(Descendants<Button>(view), item => ReferenceEquals(item.Command, settings.DownloadAndInstallCommand));
        Assert.Null(view.FindName("DownloadOptionsPanel"));
        install.Command.Execute(null);
        Assert.Equal(1, downloads);
        await Task.Delay(TimeSpan.FromMilliseconds(250));
        Assert.InRange(install.Opacity, 0.99, 1);
        SavePreview(view, "settings-" + theme);
        settingsTabs.SelectedIndex = 1;
        Layout(host, width, height);
        var button = Assert.Single(Descendants<Button>(view), item => ReferenceEquals(item.Command, settings.OpenMigrationWizardCommand));
        Assert.True(button.IsEnabled);
        button.Command!.Execute(null);
        Assert.Equal(1, calls);
        Assert.Equal(Strings.Settings_MigrationWizard, button.Content);
        bool? selected = null;
        var migration = new StorageMigrationView("destination", "sources", _ =>
        {
            selected = true;
            return Task.CompletedTask;
        });
        if (settingsShell is null) host.Child = migration;
        else
        {
            settingsShell.ShowPage(migration, Strings.Settings_MigrationWizard);
            Assert.Same(migration, settingsShell.CurrentPage);
        }
        Layout(host, width, height);
        var bar = Assert.IsType<ProgressBar>(migration.FindName("MigrationProgressBar"));
        if (theme == "pda")
        {
            Assert.Same(bar.FindResource("ModArchiveProgressFillBrush"), bar.Foreground);
            Assert.Same(bar.FindResource("ModArchiveProgressTrackBrush"), bar.Background);
            Assert.Same(bar.FindResource("StrokeBrush"), bar.BorderBrush);
        }
        else Assert.Equal(Color.FromRgb(0xD1, 0x8B, 0x22), Assert.IsType<SolidColorBrush>(bar.Foreground).Color);
        Assert.True(Assert.IsType<Button>(migration.FindName("ProfilesOnlyButton")).IsEnabled);
        Assert.Null(migration.FindName("TransferButton"));
        Assert.Equal(Strings.Migration_ProfilesOnly, Assert.IsType<Button>(migration.FindName("ProfilesOnlyButton")).Content);
        Assert.IsType<Button>(migration.FindName("ProfilesOnlyButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(selected);
        Assert.Equal(1, Assert.IsType<ProgressBar>(migration.FindName("MigrationProgressBar")).Value);
    }

    private static void WizardRendersNavigatesAndInstallsThroughBoundControls(string theme)
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ru");
        PdaThemeSelector.UseNewTheme = theme == "pda-new";
        using var wizard = CreateWizard();
        var view = new FomodInstallerContentView { DataContext = wizard };
        var host = new Border { Resources = ReadAppResources(), Child = view };
        view.UsePdaTheme = theme != "classic";
        Layout(host, theme == "classic" ? 920 : 880, 530);

        var radios = Descendants<RadioButton>(view).Where(button => button.Visibility == Visibility.Visible).ToArray();
        Assert.Equal(2, radios.Length);
        radios[1].SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, true);
        Assert.True(wizard.CurrentStep!.Groups[0].Options[1].IsSelected);
        Assert.False(wizard.CurrentStep.Groups[0].Options[0].IsSelected);
        Assert.Same(wizard.CurrentStep.Groups[0].Options[1], wizard.PreviewOption);
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Layout(host, theme == "classic" ? 920 : 880, 530);
        Assert.False(radios[0].IsChecked);
        Assert.True(radios[1].IsChecked);
        foreach (var card in Descendants<Border>(view).Where(border => ReferenceEquals(border.Style, view.Resources["FomodOptionCard"])))
        {
            var option = Assert.IsType<FomodInstallerOption>(card.DataContext);
            var expectedUnselectedBrush = theme == "classic" ? "ClassicSurfaceBorderBrush" : "StrokeBrush";
            Assert.Same(view.FindResource(option.IsSelected ? "AccentGreenBrush" : expectedUnselectedBrush), card.BorderBrush);
        }
        SavePreview(host, theme);
        var next = Assert.Single(Descendants<Button>(view), button => ReferenceEquals(button.Command, wizard.NextCommand));
        Assert.True(next.IsVisible || next.Visibility == Visibility.Visible);
        next.Command!.Execute(null);
        Assert.Equal(1, wizard.CurrentStepIndex);
        Layout(host, 880, 530);
        var checkBoxes = Descendants<CheckBox>(view).Where(button => button.Visibility == Visibility.Visible).ToArray();
        Assert.Equal(2, checkBoxes.Length);
        foreach (var checkBox in checkBoxes)
            checkBox.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, true);
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Layout(host, 880, 530);
        Assert.All(wizard.CurrentStep!.Groups[0].Options, option => Assert.True(option.IsSelected));
        Assert.All(checkBoxes, checkBox =>
        {
            Assert.True(checkBox.IsChecked);
            var mark = Assert.IsType<Image>(checkBox.Template.FindName("Mark", checkBox));
            Assert.Same(view.FindResource("RadiationOnImage"), mark.Source);
        });
        checkBoxes[0].SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, false);
        Assert.False(wizard.CurrentStep.Groups[0].Options[0].IsSelected);
        Assert.True(wizard.CurrentStep.Groups[0].Options[1].IsSelected);
        checkBoxes[0].SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, true);
        wizard.BackCommand.Execute(null);
        wizard.NextCommand.Execute(null);
        Assert.All(wizard.CurrentStep!.Groups[0].Options, option => Assert.True(option.IsSelected));
        var install = Assert.Single(Descendants<Button>(view), button => ReferenceEquals(button.Command, wizard.InstallCommand));
        Assert.Equal(Visibility.Visible, install.Visibility);
        install.Command!.Execute(null);
        Assert.True(wizard.Completion.IsCompletedSuccessfully);
        var selection = wizard.Completion.Result;
        Assert.NotNull(selection);
        Assert.True(selection.IsSelected(0, 0, 1));
        Assert.True(selection.IsSelected(1, 0, 0));
        Assert.True(selection.IsSelected(1, 0, 1));
        Assert.Equal(3, FomodSelector.ResolveFiles(CreateModule(), selection).Count);
    }

    private static void ClassicWindowCloseCancelsAndPdaPageReplacementCancels()
    {
        using var classicWizard = CreateWizard();
        var window = new FomodInstallerWindow(classicWizard) { Resources = ReadAppResources() };
        Assert.IsType<FomodInstallerContentView>(window.Content);
        window.Close();
        Assert.True(classicWizard.Completion.IsCompletedSuccessfully);
        Assert.Null(classicWizard.Completion.Result);

        using var pdaWizard = CreateWizard();
        var shell = new PdaMainView { Resources = ReadAppResources() };
        var content = new FomodInstallerContentView { DataContext = pdaWizard };
        shell.ShowPage(content, Strings.Fomod_Title, lifetime: pdaWizard);
        content.UsePdaTheme = true;
        Layout(shell, 1200, 823);
        shell.ShowProfilePage();
        Assert.True(pdaWizard.Completion.IsCompletedSuccessfully);
        Assert.Null(pdaWizard.Completion.Result);
    }

    private static async Task FolderRequestsUseExistingWizardForBothInterfacesAsync(Application application)
    {
        var root = Path.Combine(Path.GetTempPath(), "FomodProfileUi", Guid.NewGuid().ToString("N"));
        var dialogs = new TestDialogs();
        var model = MainViewModelTests.CreateViewModel(root, dialogs);
        var owner = new Window();
        new System.Windows.Interop.WindowInteropHelper(owner).EnsureHandle();
        application.MainWindow = owner;
        try
        {
            await MainViewModelTests.WaitForSettingsLoadedAsync(model);
            var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
            var profile = new ModProfile { Name = "Folder installation", GameInstallPath = game, ModInstallPath = Path.Combine(root, "installed") };
            model.AddCreatedProfile(profile);
            var plain = Directory.CreateDirectory(Path.Combine(root, "plain")).FullName;
            await model.AddModFolderAsync(plain);
            Assert.Equal(plain, Assert.Single(profile.Mods).SourcePath);
            Assert.False(Directory.Exists(profile.ModInstallPath));

            model.IsPdaInterfaceEnabled = true;
            EventHandler<FomodInstallerViewModel> accept = (_, wizard) =>
            {
                Assert.True(model.IsBuilding);
                Assert.False(model.AddModCommand.CanExecute(null));
                wizard.CurrentStep!.Groups[0].Options[1].IsSelected = true;
                wizard.InstallCommand.Execute(null);
            };
            model.FomodInstallRequested += accept;
            var source = CreateFolderPackage(root, "pda-folder");
            await model.AddModFolderAsync(source);
            Assert.True(dialogs.Error is null, dialogs.Error);
            Assert.Equal(2, profile.Mods.Count);
            var installed = profile.Mods[1].SourcePath;
            Assert.NotEqual(source, installed);
            Assert.Equal("B", File.ReadAllText(Path.Combine(installed, "gamedata/chosen.txt")));
            Assert.Equal("A", File.ReadAllText(Path.Combine(source, "a.txt")));
            Assert.False(model.IsBuilding);
            Assert.True(model.IsModArchiveInstallCompleted);
            Assert.Empty(application.Windows.OfType<FomodInstallerWindow>());

            var dropped = CreateFolderPackage(root, "dropped-folder");
            await model.AddDroppedModsAsync([dropped, dropped]);
            Assert.Equal(3, profile.Mods.Count);
            Assert.NotEqual(dropped, profile.Mods[2].SourcePath);
            model.FomodInstallRequested -= accept;

            EventHandler<FomodInstallerViewModel> cancel = (_, wizard) => wizard.CancelCommand.Execute(null);
            model.FomodInstallRequested += cancel;
            var cancelled = CreateFolderPackage(root, "cancelled-folder");
            await model.AddModFolderAsync(cancelled);
            Assert.Equal(3, profile.Mods.Count);
            Assert.False(Directory.Exists(Path.Combine(profile.ModInstallPath, "cancelled-folder")));
            Assert.True(File.Exists(Path.Combine(cancelled, "fomod/ModuleConfig.xml")));
            Assert.False(model.IsInstallingModArchive);
            model.FomodInstallRequested -= cancel;

            model.IsPdaInterfaceEnabled = false;
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            timer.Tick += (_, _) =>
            {
                var window = application.Windows.OfType<FomodInstallerWindow>().FirstOrDefault();
                if (window?.DataContext is not FomodInstallerViewModel wizard || !window.IsVisible) return;
                timer.Stop();
                wizard.InstallCommand.Execute(null);
            };
            timer.Start();
            try { await model.AddModFolderAsync(CreateFolderPackage(root, "classic-folder")); }
            finally { timer.Stop(); }
            Assert.True(dialogs.Error is null, dialogs.Error);
            Assert.Equal(4, profile.Mods.Count);
            Assert.Equal("A", File.ReadAllText(Path.Combine(profile.Mods[3].SourcePath, "gamedata/chosen.txt")));
            Assert.False(model.IsBuilding);
        }
        finally
        {
            await model.CleanupAsync();
            owner.Close();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private sealed class TestDialogs : DialogService
    {
        public string? Error { get; private set; }
        public override void ShowError(string title, string message) => Error = message;
    }

    private static string CreateFolderPackage(string root, string name)
    {
        var source = Path.Combine(root, name);
        Directory.CreateDirectory(Path.Combine(source, "fomod"));
        File.WriteAllText(Path.Combine(source, "a.txt"), "A");
        File.WriteAllText(Path.Combine(source, "b.txt"), "B");
        File.WriteAllText(Path.Combine(source, "fomod/ModuleConfig.xml"), """
            <config><moduleName>M</moduleName><installSteps order="Explicit"><installStep name="S">
            <optionalFileGroups><group name="G" type="SelectExactlyOne"><plugins order="Explicit">
            <plugin name="A"><files><file source="a.txt" destination="gamedata/chosen.txt"/></files><typeDescriptor><type name="Recommended"/></typeDescriptor></plugin>
            <plugin name="B"><files><file source="b.txt" destination="gamedata/chosen.txt"/></files><typeDescriptor><type name="Optional"/></typeDescriptor></plugin>
            </plugins></group></optionalFileGroups></installStep></installSteps></config>
            """);
        return source;
    }

    [Fact]
    public void InvalidImageDoesNotCrashOrHoldPackageFileOpen()
    {
        RunSta(() =>
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".png");
            try
            {
                File.WriteAllText(path, "not an image");
                var converter = new FomodImageConverter();
                Assert.Same(DependencyProperty.UnsetValue, converter.Convert(path, typeof(ImageSource), null, CultureInfo.InvariantCulture));
                File.Delete(path);
                Assert.False(File.Exists(path));
            }
            finally
            {
                File.Delete(path);
            }
        });
    }

    [Fact]
    public void ValidImageIsDecodedWithoutKeepingStagingOpen()
    {
        RunSta(() =>
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".png");
            try
            {
                var image = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null,
                    new byte[] { 0, 100, 0, 255, 0, 100, 0, 255, 0, 100, 0, 255, 0, 100, 0, 255 }, 8);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using (var stream = File.Create(path)) encoder.Save(stream);
                var result = new FomodImageConverter().Convert(path, typeof(ImageSource), null, CultureInfo.InvariantCulture);
                Assert.True(Assert.IsType<BitmapImage>(result).IsFrozen);
                File.Delete(path);
                Assert.False(File.Exists(path));
            }
            finally { File.Delete(path); }
        });
    }

    private static FomodInstallerViewModel CreateWizard() => new(CreateModule(), Path.GetTempPath());

    [Theory]
    [InlineData(2, 2, 2, 2)]
    [InlineData(10, 1200, 4, 480)]
    [InlineData(1200, 10, 480, 4)]
    [InlineData(1200, 800, 480, 320)]
    [InlineData(800, 1200, 320, 480)]
    public void ImageDecodeBoundsBothDimensionsWithoutUpscaling(int width, int height, int expectedWidth, int expectedHeight)
    {
        RunSta(() =>
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".png");
            try
            {
                var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null,
                    new byte[width * height * 4], width * 4);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(source));
                using (var stream = File.Create(path)) encoder.Save(stream);
                var result = Assert.IsType<BitmapImage>(new FomodImageConverter().Convert(path, typeof(ImageSource), null, CultureInfo.InvariantCulture));
                Assert.Equal(expectedWidth, result.PixelWidth);
                Assert.Equal(expectedHeight, result.PixelHeight);
                Assert.True(result.IsFrozen);
                File.Delete(path);
                Assert.False(File.Exists(path));
            }
            finally { File.Delete(path); }
        });
    }

    private static FomodModule CreateModule() => new("Atmosphere & Textures", [],
    [
        new("Качество текстур", null, [new("Разрешение", FomodGroupType.SelectExactlyOne,
        [
            new("2K — сбалансированный", "Подходит для большинства видеокарт. Сохраняет атмосферу Зоны и умеренное потребление памяти.",
                FomodPluginType.Recommended, [], [new("2k", "gamedata", 0)], new Dictionary<string, string>()),
            new("4K — максимальная детализация", "Детализированные поверхности, оружие и окружение. Рекомендуется видеокарта с 8 ГБ видеопамяти или больше.",
                FomodPluginType.Optional, [], [new("4k", "gamedata", 0)], new Dictionary<string, string>())
        ])]),
        new("Дополнения", null, [new("Необязательные компоненты", FomodGroupType.SelectAny,
        [
            new("Обновлённые звуки окружения", "Звуки ветра и аномалий.", FomodPluginType.Optional, [], [new("sound", "gamedata/sounds", 0)], new Dictionary<string, string>()),
            new("Новые иконки", "Иконки предметов.", FomodPluginType.Optional, [], [new("icons", "gamedata/textures", 0)], new Dictionary<string, string>())
        ])])
    ], []);

    private static ResourceDictionary ReadAppResources()
    {
        var project = FindProjectRoot();
        var document = XDocument.Load(Path.Combine(project, "App.xaml"));
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var dictionary = document.Root!.Element(presentation + "Application.Resources")!.Element(presentation + "ResourceDictionary")!;
        dictionary.SetAttributeValue(XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml");
        dictionary.SetAttributeValue(XNamespace.Xmlns + "res", "clr-namespace:StalkerModLauncher.Resources;assembly=CORDON");
        return (ResourceDictionary)XamlReader.Parse(dictionary.ToString(), new ParserContext
        {
            BaseUri = new Uri("pack://application:,,,/CORDON;component/App.xaml")
        });
    }

    private static void Layout(FrameworkElement view, double width, double height)
    {
        view.Measure(new Size(width, height));
        view.Arrange(new Rect(0, 0, width, height));
        view.UpdateLayout();
    }

    private static void SavePreview(FrameworkElement view, string name)
    {
        var directory = Environment.GetEnvironmentVariable("FOMOD_SMOKE_OUTPUT");
        if (string.IsNullOrEmpty(directory)) return;
        Directory.CreateDirectory(directory);
        var bitmap = new RenderTargetBitmap((int)view.ActualWidth, (int)view.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(view);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(directory, "fomod-" + name + ".png"));
        encoder.Save(stream);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) yield return match;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in Descendants<T>(VisualTreeHelper.GetChild(root, index))) yield return child;
    }

    private static string FindProjectRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "src", "StalkerModLauncher");
            if (File.Exists(Path.Combine(candidate, "StalkerModLauncher.csproj"))) return candidate;
        }
        throw new DirectoryNotFoundException("Project root not found.");
    }

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
            finally { System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "UI test timed out.");
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}

[CollectionDefinition("Fomod UI", DisableParallelization = true)]
public sealed class FomodUiGroup;
