using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using StalkerModLauncher.Models;
using StalkerModLauncher.Resources;
using StalkerModLauncher.Services;
using StalkerModLauncher.Themes;
using StalkerModLauncher.ViewModels;
using StalkerModLauncher.Views;
using StalkerModLauncher.Views.Controls;
using Xunit;

namespace StalkerModLauncher.Tests;

public sealed class LauncherShellUiTests
{
    [Fact]
    public void LauncherSettingsRendersAtClassicAndPdaContentSize()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var model = new LauncherSettingsViewModel(
                    LauncherPreferences.Default, Path.GetTempPath(), _ => Task.CompletedTask,
                    new DialogService(), () => Task.FromResult(new LauncherUpdateResult("1.0", "1.0", string.Empty, false)));

                AssertLauncherSettingsTabs(CreateThemeHost(), model, isPda: false);
                AssertLauncherSettingsTabs(CreatePdaThemeHost(), model, isPda: true);

                var originalAtlas = new FormatConvertedBitmap(
                    PdaThemeSelector.CurrentDrawerAtlas,
                    PixelFormats.Bgra32,
                    null,
                    0);
                PdaThemeSelector.UseNewTheme = true;
                var neutralAtlas = PdaThemeSelector.CurrentDrawerAtlas;
                Assert.Equal(PixelFormats.Bgra32, neutralAtlas.Format);
                var stride = neutralAtlas.PixelWidth * 4;
                var originalPixels = new byte[stride * originalAtlas.PixelHeight];
                var pixels = new byte[stride * neutralAtlas.PixelHeight];
                originalAtlas.CopyPixels(originalPixels, stride, 0);
                neutralAtlas.CopyPixels(pixels, stride, 0);
                Assert.Equal(
                    Enumerable.Range(0, neutralAtlas.PixelWidth * neutralAtlas.PixelHeight)
                        .Select(pixel => originalPixels[(pixel * 4) + 3]),
                    Enumerable.Range(0, neutralAtlas.PixelWidth * neutralAtlas.PixelHeight)
                        .Select(pixel => pixels[(pixel * 4) + 3]));

                var newPda = CreatePdaThemeHost(useNewTheme: true);
                newPda.Width = 959;
                newPda.Height = 424;
                AssertLauncherSettingsTabs(newPda, model, isPda: true);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                PdaThemeSelector.UseNewTheme = false;
                System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(failure);
    }

    private static void AssertLauncherSettingsTabs(Grid host, LauncherSettingsViewModel model, bool isPda)
    {
        var view = new LauncherSettingsView { DataContext = model };
        host.Children.Add(view);
        var size = new Size(host.Width, host.Height);
        host.Measure(size);
        host.Arrange(new Rect(size));

        var tabs = Assert.IsType<TabControl>(view.FindName("SettingsTabs"));
        Assert.Equal(Dock.Left, tabs.TabStripPlacement);
        Assert.Equal(0, tabs.SelectedIndex);
        Assert.Equal(
            new[] { Strings.Settings_InterfaceHeading, Strings.Settings_DataHeading, Strings.Settings_LoggingHeading, Strings.Settings_UpdateHeading },
            tabs.Items.Cast<TabItem>().Select(tab => Assert.IsType<string>(tab.Header)));

        var panel = Assert.IsType<Border>(view.FindName("SettingsPanelBorder"));
        Assert.Equal(new CornerRadius(isPda ? 0 : 8), panel.CornerRadius);
        var pageBrush = Assert.IsType<SolidColorBrush>(host.FindResource(isPda ? "PdaPageBackgroundBrush" : "WindowBackgroundBrush"));
        var cardBrush = Assert.IsType<SolidColorBrush>(host.FindResource(isPda ? "PanelBrush" : "LauncherSettingsCardBrush"));
        Assert.Equal(pageBrush.Color, Assert.IsType<SolidColorBrush>(panel.Background).Color);

        for (var index = 0; index < tabs.Items.Count; index++)
        {
            tabs.SelectedIndex = index;
            host.UpdateLayout();

            var page = Assert.IsType<ScrollViewer>(tabs.SelectedContent);
            Assert.True(view.IsAncestorOf(page));
            var cards = Assert.IsType<StackPanel>(page.Content);
            foreach (var card in cards.Children.OfType<Border>())
            {
                Assert.Equal(cardBrush.Color, Assert.IsType<SolidColorBrush>(card.Background).Color);
                Assert.Same(host.FindResource("AccentBrush"), card.BorderBrush);
                Assert.Equal(new Thickness(4, 0, 0, 0), card.BorderThickness);
                Assert.Equal(isPda ? new CornerRadius(0) : new CornerRadius(0, 7, 7, 0), card.CornerRadius);
                Assert.True(card.ActualWidth > 0);
            }

            var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(host);
        }

        var download = Assert.IsType<Button>(view.FindName("DownloadAndInstallButton"));
        Assert.Same(model.DownloadAndInstallCommand, download.Command);
        Assert.False(download.IsEnabled);
        var release = Assert.IsType<Button>(view.FindName("OpenReleaseButton"));
        Assert.Same(model.OpenReleaseCommand, release.Command);
        Assert.False(release.IsEnabled);
    }

    [Fact]
    public void TrayPanelHidesBackendSelectionAndAnimatesPlayButton()
    {
        var trayDocument = LoadProjectXaml("Views", "TrayProfilePanel.xaml");
        var sidebarDocument = LoadProjectXaml("Views", "Controls", "ProfileSidebarView.xaml");
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

        var traySidebar = trayDocument.Descendants()
            .Single(element => element.Name.LocalName == "ProfileSidebarView");
        var trayStyle = sidebarDocument.Descendants(presentation + "Style")
            .Single(style => (string?)style.Attribute(xaml + "Key") == "TrayProfileListBoxItemStyle");

        Assert.Equal("True", (string?)traySidebar.Attribute("IsTrayMode"));
        Assert.Empty(trayDocument.Descendants(presentation + "ComboBox"));
        Assert.DoesNotContain("SecondaryProfileActionCommand", trayStyle.ToString());
        Assert.Contains("PrimaryProfileActionCommand", trayStyle.ToString());
        Assert.DoesNotContain("Workspace", trayStyle.ToString());
        Assert.DoesNotContain("USVFS", trayStyle.ToString());
        Assert.Contains("Strings.Common_Launch", trayStyle.ToString());
        Assert.DoesNotContain("Запустить профиль", trayStyle.ToString());
        Assert.Contains(
            sidebarDocument.Descendants(presentation + "Setter"),
            setter => (string?)setter.Attribute("Property") == "MaxHeight" &&
                      (string?)setter.Attribute("Value") == "34");
        Assert.DoesNotContain("IsSelected", trayStyle.ToString());
        var profileList = sidebarDocument.Descendants(presentation + "ListBox")
            .Single(element => (string?)element.Attribute(xaml + "Name") == "ProfilesList");
        Assert.Null(profileList.Attribute("SelectedItem"));
        Assert.Contains(
            sidebarDocument.Descendants(presentation + "DataTrigger")
                .Where(trigger => (string?)trigger.Attribute("Value") == "True")
                .SelectMany(trigger => trigger.Elements(presentation + "Setter")),
            setter => (string?)setter.Attribute("Property") == "SelectedItem" &&
                      (string?)setter.Attribute("Value") == "{x:Null}");
        Assert.Contains(
            trayStyle.Descendants(presentation + "Setter"),
            setter => (string?)setter.Attribute("Property") == "Focusable" &&
                      (string?)setter.Attribute("Value") == "False");
        Assert.Contains("Property=\"Foreground\" Value=\"{DynamicResource TextBrush}\"", sidebarDocument.ToString());
        Assert.Contains(
            trayStyle.Descendants(presentation + "DoubleAnimation"),
            animation => (string?)animation.Attribute("Storyboard.TargetName") == "ProfileActions" &&
                         (string?)animation.Attribute("To") == "1" &&
                         (string?)animation.Attribute("Duration") == "0:0:0.18");
        var profileActionsExit = trayStyle.Descendants(presentation + "DoubleAnimation")
            .Single(animation =>
                (string?)animation.Attribute("Storyboard.TargetName") == "ProfileActions" &&
                (string?)animation.Attribute("Storyboard.TargetProperty") ==
                "(UIElement.RenderTransform).(TranslateTransform.X)" &&
                (string?)animation.Attribute("To") == "18");
        var exitDuration = (string?)profileActionsExit.Attribute("Duration");
        Assert.NotNull(exitDuration);
        Assert.Equal(
            TimeSpan.FromMilliseconds(200),
            TimeSpan.Parse(exitDuration!, CultureInfo.InvariantCulture));
        Assert.Equal("BitmapCache", (string?)trayDocument.Descendants(presentation + "Grid")
            .Single(element => (string?)element.Attribute(xaml + "Name") == "PanelRoot")
            .Attribute("CacheMode"));
        Assert.Equal("Window", trayDocument.Root?.Name.LocalName);
        Assert.Equal("None", (string?)trayDocument.Root?.Attribute("WindowStyle"));
        Assert.Equal("False", (string?)trayDocument.Root?.Attribute("ShowInTaskbar"));
        Assert.Equal("Window_OnDeactivated", (string?)trayDocument.Root?.Attribute("Deactivated"));
        Assert.Contains("HasLaunchError", sidebarDocument.ToString());
        Assert.Contains("LaunchErrorSummary", sidebarDocument.ToString());
        Assert.Contains("Text=\"!\"", sidebarDocument.ToString());
        Assert.Contains(
            trayStyle.Descendants(presentation + "DataTrigger"),
            trigger => (string?)trigger.Attribute("Binding") == "{Binding HasLaunchError}" &&
                       (string?)trigger.Attribute("Value") == "True");
    }

    [Fact]
    public void AnomalyAutomaticRendererIsNamedLauncherInBothInterfaces()
    {
        var classic = LoadProjectXaml("Views", "ProfileSettingsWindow.xaml").ToString();
        var pda = LoadProjectXaml("Views", "Controls", "PdaProfileSettingsView.xaml").ToString();

        Assert.Contains("Strings.SettingsProfile_Launcher", classic);
        Assert.Contains("Strings.SettingsProfile_Launcher", pda);
        Assert.DoesNotContain("Content=\"Авто\"", classic);
        Assert.DoesNotContain("Content=\"Авто\"", pda);
    }

    [Fact]
    public void ProfileSettingsDoNotLabelBackendsAsStable()
    {
        var classic = LoadProjectXaml("Views", "ProfileSettingsWindow.xaml").ToString();
        var pda = LoadProjectXaml("Views", "Controls", "PdaProfileSettingsView.xaml").ToString();

        Assert.DoesNotContain("Workspace — стабильный", classic);
        Assert.DoesNotContain("USVFS — стабильный", classic);
        Assert.DoesNotContain("Workspace — стабильный", pda);
        Assert.DoesNotContain("USVFS — стабильный", pda);
        Assert.DoesNotContain("эксперимент", classic, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("эксперимент", pda, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SharedModPanelUsesFlatVirtualizedCollapsibleGroups()
    {
        var panel = LoadProjectXaml("Views", "Controls", "ModPanelView.xaml").ToString();
        var code = LoadProjectText("Views", "Controls", "ModPanelView.xaml.cs");

        Assert.DoesNotContain("ListView.GroupStyle", panel);
        Assert.DoesNotContain("GroupItem", panel);
        Assert.DoesNotContain("RequestBringIntoView", panel);
        Assert.DoesNotContain("Strings.Mod_CreateGroup", panel);
        Assert.DoesNotContain("Strings.Mod_MoveToGroup", panel);
        Assert.Contains("const int visibleGroupCount = 5", code);
        Assert.Contains("PreviewMouseWheel", code);
        Assert.Contains("CreateLeftClickMenuItem(\"▲\"", code);
        Assert.Contains("CreateLeftClickMenuItem(\"▼\"", code);
        Assert.Contains("HorizontalContentAlignment = HorizontalAlignment.Center", code);
        Assert.Contains("Strings.Mod_MoveToGroupStart", code);
        Assert.Contains("Strings.Mod_MoveToGroupEnd", code);
        Assert.Contains("Strings.Mod_DisableGroup", code);
        Assert.Contains("Strings.Mod_CollapseAllGroups", code);
        Assert.Contains("Strings.Mod_ExpandAllGroups", code);
        Assert.Contains("SetModGroupEnabled(groupName, !groupEnabled)", code);
        Assert.Contains("GroupDragPayload", code);
        Assert.Contains("ListEndDropLine", panel);
        Assert.Contains("MinimumHorizontalDragDistance &&", code);
        Assert.Contains("PreviewMouseMove=\"ModsList_OnMouseMove\"", panel);
        Assert.Contains("PreviewKeyDown=\"ModPanel_OnPreviewKeyDown\"", panel);
        Assert.Contains("PreviewKeyDown=\"ModsList_OnPreviewKeyDown\"", panel);
        Assert.Contains("FindAncestor<Border>(source, \"ModGroupHeader\")", code);
        Assert.DoesNotContain("ModGroupHeader_OnPreviewMouseLeftButtonDown", panel);
        Assert.Contains("RestoreSelection(payload.Mods, scrollIntoView: false)", code);
        Assert.DoesNotContain("_preserveScrollDuringDrop", code);
        Assert.DoesNotContain("RestoreScrollAfterDrop", code);
        Assert.Contains("MoveModGroupByOffset(groupName, -1)", code);
        Assert.Contains("MoveModGroupByOffset(groupName, 1)", code);
        var modStyles = LoadProjectXaml("Themes", "MainWindowStyles.xaml").ToString();
        Assert.Contains("x:Name=\"ModGroupHeader\"", modStyles);
        Assert.Contains("x:Name=\"GroupCountBadge\"", modStyles);
        Assert.Contains("x:Name=\"GroupToggleCircle\"", modStyles);
        Assert.Contains("Background=\"{DynamicResource AccentBrush}\"", modStyles);
        Assert.Contains("MinHeight=\"26\"", modStyles);
        Assert.Contains("Binding ShowsGroupHeader", modStyles);
        Assert.Contains("Binding IsGroupCollapsed", modStyles);
        Assert.Contains("x:Name=\"GroupGuide\"", modStyles);
        Assert.Contains("Binding ViewGroupKey.IsGroup", modStyles);
        Assert.Contains("TargetName=\"RowContent\" Property=\"Margin\" Value=\"22,4,4,4\"", modStyles);
        Assert.Contains(
            "HorizontalAlignment=\"{TemplateBinding HorizontalContentAlignment}\"",
            LoadProjectXaml("App.xaml").ToString());
        Assert.Contains(
            "HorizontalAlignment=\"{TemplateBinding HorizontalContentAlignment}\"",
            LoadProjectXaml("Themes", "PdaTheme.xaml").ToString());
    }

    [Fact]
    public void GroupNamePromptUsesClassicDialogAndPdaInlinePanel()
    {
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var dialog = LoadProjectXaml("Views", "TextPromptWindow.xaml");
        var dialogButtons = dialog.Descendants(presentation + "Button").ToList();
        var cancel = Assert.Single(dialogButtons, button =>
            (string?)button.Attribute("Content") == "{x:Static res:Strings.Common_Cancel}");
        var done = Assert.Single(dialogButtons, button =>
            (string?)button.Attribute("Content") == "{x:Static res:Strings.Common_Done}");

        Assert.True(dialogButtons.IndexOf(cancel) < dialogButtons.IndexOf(done));
        Assert.Equal("{StaticResource PrimaryButtonStyle}", (string?)done.Attribute("Style"));
        Assert.Equal("220", (string?)dialog.Root?.Attribute("Height"));

        var panel = LoadProjectXaml("Views", "Controls", "ModPanelView.xaml");
        var inlinePrompt = Assert.Single(panel.Descendants(presentation + "Border"), element =>
            (string?)element.Attribute(xaml + "Name") == "GroupNamePromptPanel");
        Assert.Equal("{DynamicResource ModArchiveProgressPanelStyle}", (string?)inlinePrompt.Attribute("Style"));
        Assert.Equal("Collapsed", (string?)inlinePrompt.Attribute("Visibility"));
        Assert.Equal("2", (string?)inlinePrompt.Attribute("Grid.Row"));
        Assert.Equal("0,8,0,0", (string?)inlinePrompt.Attribute("Margin"));
        Assert.Null(inlinePrompt.Attribute("MaxWidth"));
        Assert.DoesNotContain("GroupNamePromptTitle", panel.ToString());

        var pdaMainDocument = LoadProjectXaml("Views", "Controls", "PdaMainView.xaml");
        var pdaMain = pdaMainDocument.ToString();
        var inlineError = Assert.Single(pdaMainDocument.Descendants(presentation + "Border"), element =>
            (string?)element.Attribute(xaml + "Name") == "InlineErrorPanel");
        Assert.Equal("18,10", (string?)inlineError.Attribute("Margin"));
        var code = LoadProjectText("Views", "Controls", "ModPanelView.xaml.cs");
        Assert.Contains("UsePdaTheme=\"True\"", pdaMain);
        Assert.Contains("if (!UsePdaTheme)", code);
        Assert.DoesNotContain("InputBox", LoadProjectText("Services", "DialogService.cs"));
    }

    [Fact]
    public void ProfileSettingsGroupFieldsByTaskAndKeepSaveActionsOutsideTabs()
    {
        var interfaces = new[]
        {
            LoadProjectXaml("Views", "ProfileSettingsWindow.xaml"),
            LoadProjectXaml("Views", "Controls", "PdaProfileSettingsView.xaml")
        };

        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        foreach (var document in interfaces)
        {
            var tabs = document.Descendants(presentation + "TabItem").ToArray();
            Assert.Equal(3, tabs.Length);
            Assert.Equal("Left", (string?)Assert.Single(document.Descendants(presentation + "TabControl")).Attribute("TabStripPlacement"));
            Assert.Empty(document.Descendants(presentation + "Expander"));
            var panelStyle = document.Root!.Name.LocalName == "Window"
                ? "{StaticResource ProfileSettingPanelStyle}"
                : "{StaticResource ProfilePdaSettingPanelStyle}";
            Assert.Equal([4, 5, 4], tabs.Select(tab => tab.Descendants(presentation + "Border").Count(border =>
                (string?)border.Attribute("Style") == panelStyle)));
            Assert.Contains("IsDiscordStatusEnabled", tabs[0].ToString());
            Assert.Contains("IsStandalone", tabs[0].ToString());
            var standalone = Assert.Single(tabs[0].Descendants(presentation + "CheckBox"), checkBox =>
                (string?)checkBox.Attribute("IsChecked") == "{Binding IsStandalone}");
            Assert.Contains("Strings.SettingsProfile_StandaloneHint", standalone.ToString());
            Assert.Contains("ExecutableRelativePath", tabs[1].ToString());
            Assert.Contains("LaunchArguments", tabs[1].ToString());
            Assert.Contains("AnomalyUseAvx", tabs[1].ToString());
            Assert.Contains("FsgameSourceDisplay", tabs[1].ToString());
            Assert.Contains("UseBaseGameData", tabs[2].ToString());
            Assert.Contains("ModInstallPath", tabs[2].ToString());
            Assert.Contains("ImportMo2ModListCommand", tabs[2].ToString());

            var save = Assert.Single(document.Descendants(presentation + "Button"), button =>
                (string?)button.Attribute("Content") == "{x:Static res:Strings.SettingsProfile_Apply}");
            Assert.DoesNotContain(save.Ancestors(), element => element.Name == presentation + "TabControl");
            Assert.DoesNotContain("GroupName=", document.ToString());
        }
    }

    [Fact]
    public void ProfileSettingsNavigationKeepsHandCursorAndFocusInsideHeaders()
    {
        static Cursor QueryCursor(UIElement element)
        {
            var query = new QueryCursorEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
            {
                RoutedEvent = Mouse.QueryCursorEvent
            };
            element.RaiseEvent(query);
            return query.Cursor;
        }

        Exception? failure = null;
        var thread = new Thread(() =>
        {
            Window? window = null;
            try
            {
                var host = CreateThemeHost();
                host.Cursor = Cursors.Arrow;
                host.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("/CORDON;component/Themes/ProfileSettingsStyles.xaml", UriKind.Relative)
                });
                var tabs = new TabControl { TabStripPlacement = Dock.Left };
                for (var index = 0; index < 3; index++)
                {
                    var page = new StackPanel();
                    page.Children.Add(new TextBox { Cursor = Cursors.IBeam });
                    page.Children.Add(new Button { Cursor = Cursors.Hand });
                    tabs.Items.Add(new TabItem { Header = index.ToString(CultureInfo.InvariantCulture), Content = new ScrollViewer { Content = page } });
                }
                host.Children.Add(tabs);
                window = new Window
                {
                    Content = host,
                    SizeToContent = SizeToContent.WidthAndHeight,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                    Left = -10000,
                    Top = -10000
                };
                window.Show();
                for (var attempt = 0; attempt < 18; attempt++)
                {
                    var item = (TabItem)tabs.Items[attempt % tabs.Items.Count];
                    for (var click = 0; click < 2; click++)
                    {
                        item.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                        {
                            RoutedEvent = Mouse.MouseDownEvent,
                            Source = item
                        });
                    }
                    host.UpdateLayout();
                    Assert.Same(item, tabs.SelectedItem);
                    var scroll = Assert.IsType<ScrollViewer>(item.Content);
                    Assert.Null(scroll.FocusVisualStyle);
                    var page = (StackPanel)scroll.Content;
                    Assert.Same(Cursors.Arrow, QueryCursor(page));
                    Assert.Same(Cursors.IBeam, QueryCursor((TextBox)page.Children[0]));
                    Assert.Same(Cursors.Hand, QueryCursor((Button)page.Children[1]));
                    var header = Assert.IsType<Border>(VisualTreeHelper.GetChild(item, 0));
                    Assert.Same(Cursors.Hand, QueryCursor(header));
                    Assert.Equal(new Thickness(0), header.BorderThickness);
                    Assert.Null(item.FocusVisualStyle);
                    Assert.True(item.Focus());
                    Assert.True(item.IsKeyboardFocused);
                    var label = Assert.IsType<ContentPresenter>(item.Template.FindName("HeaderContent", item));
                    Assert.Equal(FontWeights.SemiBold, label.GetValue(System.Windows.Documents.TextElement.FontWeightProperty));
                    Assert.Equal(FontWeights.SemiBold, Assert.IsType<TextBlock>(VisualTreeHelper.GetChild(label, 0)).FontWeight);
                    Assert.True(item.MoveFocus(new TraversalRequest(FocusNavigationDirection.Down)));
                    Assert.Equal(((attempt % tabs.Items.Count) + 1) % tabs.Items.Count, tabs.SelectedIndex);
                }
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                window?.Close();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "Profile navigation test timed out.");
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void ProfileSettingsExposeManualFsgameSelectionInBothInterfaces()
    {
        var interfaces = new[]
        {
            LoadProjectXaml("Views", "ProfileSettingsWindow.xaml").ToString(),
            LoadProjectXaml("Views", "Controls", "PdaProfileSettingsView.xaml").ToString()
        };

        Assert.All(interfaces, xaml =>
        {
            Assert.Contains("Strings.SettingsProfile_FsgameSource", xaml);
            Assert.Contains("BrowseFsgameCommand", xaml);
            Assert.Contains("ClearFsgameSourceCommand", xaml);
        });
    }

    [Fact]
    public void TrayPopupCanBeReopenedImmediately()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            TrayProfilePanel? panel = null;
            try
            {
                panel = new TrayProfilePanel();
                panel.ShowNearTray();
                Assert.True(panel.IsPanelOpen);
                panel.HidePanel();
                Assert.False(panel.IsPanelOpen);
                Assert.True(panel.WasRecentlyHidden);
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    panel.ShowNearTray();
                    Assert.True(panel.IsPanelOpen);
                    panel.HidePanel();
                    Assert.False(panel.IsPanelOpen);
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                panel?.HidePanel();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(failure);
    }

    [Fact]
    public void TrayProfileRowsBlockSelectionInput()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var sidebar = new ProfileSidebarView { IsTrayMode = true };
                var profiles = Assert.IsType<ListBox>(sidebar.FindName("ProfilesList"));
                var profileItem = new ListBoxItem();
                var input = new MouseButtonEventArgs(
                    Mouse.PrimaryDevice,
                    Environment.TickCount,
                    MouseButton.Left)
                {
                    RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent,
                    Source = profileItem
                };

                profiles.RaiseEvent(input);

                Assert.True(input.Handled);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(failure);
    }

    [Fact]
    public void BothInterfacesExposeLauncherSettingsButton()
    {
        var classic = LoadProjectXaml("Views", "Controls", "ProfileSidebarView.xaml");
        var pda = LoadProjectXaml("Views", "Controls", "PdaMainView.xaml");
        var pdaWindow = LoadProjectXaml("Views", "PdaWindow.xaml");
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

        Assert.Contains("LauncherSettingsButton_OnClick", classic.ToString());
        Assert.Contains("LauncherSettingsButton_OnClick", pda.ToString());
        Assert.Contains("/CORDON;component/Resources/PdaShell.HD.png", pda.ToString());
        Assert.Contains("/CORDON;component/Resources/AltPdaShell.png", pda.ToString());
        Assert.Contains("86,86,135,94", pda.ToString());
        var newPdaClip = Assert.Single(pda.Descendants(), element =>
            (string?)element.Attribute(xaml + "Key") == "NewPdaScreenClip");
        Assert.Equal("0,0,1083,597", (string?)newPdaClip.Attribute("Rect"));
        Assert.Equal("17", (string?)newPdaClip.Attribute("RadiusX"));
        Assert.Equal("17", (string?)newPdaClip.Attribute("RadiusY"));
        Assert.Contains("Property=\"Width\" Value=\"1304\"", pdaWindow.ToString());
        Assert.Contains("Property=\"Height\" Value=\"777\"", pdaWindow.ToString());
        Assert.DoesNotContain("PdaSystemSettingsButtonStyle", pda.ToString());
        Assert.Equal(1, pda.Descendants()
            .Count(element => (string?)element.Attribute("Style") == "{StaticResource PdaCompactTopTabStyle}"));
        Assert.DoesNotContain("ToggleInterfaceCommand", pda.ToString());
        Assert.DoesNotContain("Вернуться к обычному интерфейсу", pda.ToString());
        Assert.Equal("3", (string?)pda.Descendants()
            .Single(element => (string?)element.Attribute("Click") == "PowerButton_OnClick")
            .Attribute("Grid.Column"));
        Assert.Equal(1, pda.Descendants()
            .Count(element => (string?)element.Attribute("Value") == "{StaticResource PdaPowerNormalBrush}"));
        Assert.DoesNotContain("ToolTip=\"Настройки лаунчера\"", classic.ToString());
        Assert.DoesNotContain("ToolTip=\"Настройки лаунчера\"", pda.ToString());
    }

    [Fact]
    public void PdaShowsErrorsInsideBothThemes()
    {
        var dialogService = new DialogService();
        string? displayedTitle = null;
        string? displayedMessage = null;
        dialogService.ErrorRequested += (title, message) =>
        {
            displayedTitle = title;
            displayedMessage = message;
        };

        dialogService.ShowError("Ошибка запуска", "Файл не найден.");

        Assert.Equal("Ошибка запуска", displayedTitle);
        Assert.Equal("Файл не найден.", displayedMessage);

        var pda = LoadProjectXaml("Views", "Controls", "PdaMainView.xaml");
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var panel = Assert.Single(pda.Descendants(), element =>
            (string?)element.Attribute(xaml + "Name") == "InlineErrorPanel");
        Assert.Equal("{DynamicResource ModArchiveProgressPanelStyle}", (string?)panel.Attribute("Style"));
        Assert.Contains("DismissErrorButton_OnClick", panel.ToString());
    }

    [Fact]
    public void NewPdaUsesSeparateNeutralPalette()
    {
        var classicTheme = LoadProjectXaml("Themes", "PdaTheme.xaml");
        var newTheme = LoadProjectXaml("Themes", "NewPdaTheme.xaml");
        var pdaMain = LoadProjectXaml("Views", "Controls", "PdaMainView.xaml");
        var profileDrawer = LoadProjectXaml("Views", "Controls", "PdaProfileDrawerView.xaml");
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

        static string BrushColor(XDocument document, XNamespace presentationNamespace, XNamespace xamlNamespace, string key) =>
            (string)document.Descendants(presentationNamespace + "SolidColorBrush")
                .Single(element => (string?)element.Attribute(xamlNamespace + "Key") == key)
                .Attribute("Color")!;

        Assert.Equal("#080C13", BrushColor(classicTheme, presentation, xaml, "WindowBackgroundBrush"));
        Assert.Equal("#17212D", BrushColor(classicTheme, presentation, xaml, "PdaMainTabBackgroundBrush"));
        Assert.Equal("#4A5866", BrushColor(classicTheme, presentation, xaml, "PdaCatalogButtonBorderBrush"));
        Assert.Equal("#0C0D0C", BrushColor(newTheme, presentation, xaml, "WindowBackgroundBrush"));
        Assert.Equal("#1A1C19", BrushColor(newTheme, presentation, xaml, "PdaMainTabBackgroundBrush"));
        Assert.Equal("#53574E", BrushColor(newTheme, presentation, xaml, "PdaCatalogButtonBorderBrush"));
        Assert.Contains("/CORDON;component/Themes/PdaTheme.xaml", newTheme.ToString());
        Assert.Contains("PdaThemeSelector.CurrentSource", pdaMain.ToString());
        Assert.Contains("PdaThemeSelector.CurrentDrawerAtlas", profileDrawer.ToString());
    }

    [Fact]
    public void ActivityLogsDoNotRepeatTheirPageTitles()
    {
        var classicLog = LoadProjectXaml("Views", "Controls", "ActivityLogView.xaml");
        var pdaLog = LoadProjectXaml("Views", "Controls", "PdaLogView.xaml");

        Assert.DoesNotContain("Text=\"Журнал\"", classicLog.ToString());
        Assert.DoesNotContain("ЖУРНАЛ ЛАУНЧЕРА", pdaLog.ToString());
    }

    [Fact]
    public void PdaCatalogModCardsHaveSquareCorners()
    {
        var catalog = LoadProjectXaml("Views", "Controls", "PdaModCatalogView.xaml");
        var card = catalog.Descendants()
            .Single(element =>
                element.Name.LocalName == "Border" &&
                (string?)element.Attribute("Padding") == "8" &&
                element.Attributes().Any(attribute =>
                    attribute.Name.LocalName == "Name" && attribute.Value == "Chrome"));

        Assert.Equal("0", (string?)card.Attribute("CornerRadius"));
    }

    [Fact]
    public void AboutPagesDoNotExposeUpdateOrInterfaceSwitchButtons()
    {
        var classicAbout = LoadProjectXaml("Views", "AboutWindow.xaml");
        var pdaAbout = LoadProjectXaml("Views", "Controls", "PdaAboutView.xaml");

        Assert.Contains("Text=\"CORDON\"", classicAbout.ToString());
        Assert.Contains("S.T.A.L.K.E.R. Mod Launcher", classicAbout.ToString());
        Assert.Contains("Text=\"CORDON\"", pdaAbout.ToString());
        Assert.Contains("S.T.A.L.K.E.R. Mod Launcher", pdaAbout.ToString());
        Assert.DoesNotContain("Проверить обновления", classicAbout.ToString());
        Assert.DoesNotContain("Интерфейс КПК", classicAbout.ToString());
        Assert.DoesNotContain("Проверить обновления", pdaAbout.ToString());
    }

    [Fact]
    public void LauncherBrandingUsesLargerClassicTextAndSingleLinePdaText()
    {
        var classicBrand = LoadProjectXaml("Views", "Controls", "LauncherBrand.xaml");
        var pdaMain = LoadProjectXaml("Views", "Controls", "PdaMainView.xaml");
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        var classicTitle = Assert.Single(classicBrand.Descendants(presentation + "TextBlock"), element =>
            (string?)element.Attribute("Text") == "CORDON");
        var classicSubtitle = Assert.Single(classicBrand.Descendants(presentation + "TextBlock"), element =>
            (string?)element.Attribute("Text") == "S.T.A.L.K.E.R. Mod Launcher");
        Assert.Equal("17", (string?)classicTitle.Attribute("FontSize"));
        Assert.Equal("10.5", (string?)classicSubtitle.Attribute("FontSize"));

        var pdaTitle = Assert.Single(pdaMain.Descendants(presentation + "TextBlock"), element =>
            element.Descendants(presentation + "Run").Any(run => (string?)run.Attribute("Text") == "CORDON"));
        Assert.Equal("NoWrap", (string?)pdaTitle.Attribute("TextWrapping"));
        Assert.Contains("S.T.A.L.K.E.R. Mod Launcher", pdaTitle.ToString());
        Assert.DoesNotContain(" — ", pdaTitle.ToString());
        Assert.Contains(pdaTitle.Descendants(presentation + "Run"), run =>
            (string?)run.Attribute("Text") == "\u00A0\u00A0");
    }

    [Fact]
    public void ClassicShellClipsRoundedPanelCornersAndRevealsToggleBackdropOnHover()
    {
        var mainWindow = LoadProjectXaml("Views", "MainWindow.xaml");
        var brand = LoadProjectXaml("Views", "Controls", "LauncherBrand.xaml");
        var styles = LoadProjectXaml("Themes", "MainWindowStyles.xaml");
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

        var backdrop = Assert.Single(
            mainWindow.Descendants(presentation + "Border"),
            element => (string?)element.Attribute(xaml + "Name") == "ClassicBackdropSource");
        Assert.Equal("7.5", (string?)backdrop.Attribute("CornerRadius"));
        var banner = Assert.Single(backdrop.Elements(presentation + "Border"));
        Assert.Equal("7.5,7.5,0,0", (string?)banner.Attribute("CornerRadius"));

        var brandSheen = Assert.Single(
            brand.Descendants(presentation + "Border"),
            element => (string?)element.Attribute("Background") == "{DynamicResource ClassicGlassSheenBrush}");
        Assert.Equal("7.5,7.5,0,0", (string?)brandSheen.Attribute("CornerRadius"));

        var toggleStyle = Assert.Single(
            styles.Descendants(presentation + "Style"),
            element => (string?)element.Attribute(xaml + "Key") == "ProfileActionsToggleButtonStyle");
        var chrome = Assert.Single(
            toggleStyle.Descendants(presentation + "Border"),
            element => (string?)element.Attribute(xaml + "Name") == "Chrome");
        Assert.Equal("Transparent", (string?)chrome.Attribute("BorderBrush"));
        var glassSurface = Assert.Single(
            toggleStyle.Descendants(presentation + "Grid"),
            element => (string?)element.Attribute(xaml + "Name") == "GlassSurface");
        Assert.Equal("Collapsed", (string?)glassSurface.Attribute("Visibility"));
        var triggers = toggleStyle.Descendants(presentation + "Trigger").ToArray();
        Assert.Contains(triggers, trigger =>
            (string?)trigger.Attribute("Property") == "IsMouseOver" &&
            (string?)trigger.Attribute("Value") == "True" &&
            trigger.Elements(presentation + "Setter").Any(setter =>
                (string?)setter.Attribute("TargetName") == "GlassSurface" &&
                (string?)setter.Attribute("Property") == "Visibility" &&
                (string?)setter.Attribute("Value") == "Visible"));
        Assert.Contains(triggers, trigger =>
            (string?)trigger.Attribute("Property") == "IsPressed" &&
            (string?)trigger.Attribute("Value") == "True" &&
            trigger.Elements(presentation + "Setter").Any(setter =>
                (string?)setter.Attribute("TargetName") == "GlassSurface" &&
                (string?)setter.Attribute("Property") == "Visibility" &&
                (string?)setter.Attribute("Value") == "Visible"));
    }

    [Fact]
    public void PdaDocksOverviewBarToModListAndUsesCleanColumnHeaders()
    {
        var pdaMain = LoadProjectXaml("Views", "Controls", "PdaMainView.xaml");
        var pdaTheme = LoadProjectXaml("Themes", "PdaTheme.xaml");
        var newPdaTheme = LoadProjectXaml("Themes", "NewPdaTheme.xaml");
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace controls = "clr-namespace:StalkerModLauncher.Views.Controls";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

        var card = Assert.Single(
            pdaMain.Descendants(presentation + "Border"),
            element => (string?)element.Attribute(xaml + "Name") == "ProfileModsCard");
        var overviewBar = Assert.Single(
            card.Descendants(presentation + "Border"),
            element => (string?)element.Attribute(xaml + "Name") == "DockedProfileOverviewBar");
        var modPanel = Assert.Single(card.Descendants(controls + "ModPanelView"));
        Assert.Equal("0", (string?)overviewBar.Attribute("Grid.Row"));
        Assert.Equal("1", (string?)modPanel.Attribute("Grid.Row"));
        Assert.Equal("True", (string?)modPanel.Attribute("UseDockedHeader"));
        Assert.Equal("True", (string?)modPanel.Attribute("UsePdaTheme"));
        Assert.DoesNotContain(pdaMain.Descendants(presentation + "Style"), style =>
            (string?)style.Attribute("TargetType") == "GridViewColumnHeader");
        Assert.DoesNotContain("PdaInlineInfoPanelStyle", pdaMain.ToString());

        foreach (var theme in new[] { pdaTheme, newPdaTheme })
        {
            Assert.Contains(theme.Descendants(presentation + "SolidColorBrush"), brush =>
                (string?)brush.Attribute(xaml + "Key") == "PdaTableHeaderForegroundBrush");
            Assert.Contains(theme.Descendants(presentation + "SolidColorBrush"), brush =>
                (string?)brush.Attribute(xaml + "Key") == "PdaTableDividerBrush");
            Assert.Contains(theme.Descendants(presentation + "SolidColorBrush"), brush =>
                (string?)brush.Attribute(xaml + "Key") == "PdaTableHeaderSeparatorBrush");
            Assert.Contains(theme.Descendants(presentation + "SolidColorBrush"), brush =>
                (string?)brush.Attribute(xaml + "Key") == "PdaTableHeaderHoverBrush");
        }
    }

    [Fact]
    public void PdaWindowExposesHotkeysAutoFitLiquidGlassCapsulesAndStatusControls()
    {
        var pdaWindow = LoadProjectXaml("Views", "PdaWindow.xaml");
        var pdaMain = LoadProjectXaml("Views", "Controls", "PdaMainView.xaml");
        var drawer = LoadProjectXaml("Views", "Controls", "PdaProfileDrawerView.xaml");
        var pdaTheme = LoadProjectXaml("Themes", "PdaTheme.xaml");
        var newPdaTheme = LoadProjectXaml("Themes", "NewPdaTheme.xaml");
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

        var bindings = pdaWindow.Descendants(presentation + "KeyBinding").ToArray();
        Assert.Contains(bindings, b => (string?)b.Attribute("Key") == "F5" && (string?)b.Attribute("Command") == "{Binding LaunchCommand}");
        Assert.Contains(bindings, b => (string?)b.Attribute("Key") == "S" && (string?)b.Attribute("Modifiers") == "Control" && (string?)b.Attribute("Command") == "{Binding SaveCommand}");
        Assert.Contains(bindings, b => (string?)b.Attribute("Key") == "N" && (string?)b.Attribute("Modifiers") == "Control" && (string?)b.Attribute("Command") == "{Binding NewProfileCommand}");
        Assert.Contains(bindings, b => (string?)b.Attribute("Key") == "D" && (string?)b.Attribute("Modifiers") == "Control" && (string?)b.Attribute("Command") == "{Binding DuplicateProfileCommand}");
        var viewbox = Assert.Single(pdaWindow.Descendants(presentation + "Viewbox"));
        Assert.Equal("Uniform", (string?)viewbox.Attribute("Stretch"));
        Assert.Equal("DownOnly", (string?)viewbox.Attribute("StretchDirection"));

        Assert.Equal(new Size(1200, 823), PdaWindow.CalculateFittedSize(useNewTheme: false, new Rect(0, 0, 1920, 1040)));
        Assert.Equal(new Size(1304, 777), PdaWindow.CalculateFittedSize(useNewTheme: true, new Rect(0, 0, 1920, 1040)));
        var smallPda1 = PdaWindow.CalculateFittedSize(useNewTheme: false, new Rect(0, 0, 1280, 720));
        Assert.True(smallPda1.Width <= 1256 && smallPda1.Height <= 696);
        Assert.True(smallPda1.Width < 1200 && smallPda1.Height < 823);
        var smallPda2 = PdaWindow.CalculateFittedSize(useNewTheme: true, new Rect(0, 0, 1280, 720));
        Assert.True(smallPda2.Width <= 1256 && smallPda2.Height <= 696);
        Assert.True(smallPda2.Width < 1304 && smallPda2.Height < 777);

        Assert.Single(pdaMain.Descendants(presentation + "Button"), b => (string?)b.Attribute(xaml + "Name") == "MinimizeButton");
        Assert.Single(pdaMain.Descendants(presentation + "Border"), b => (string?)b.Attribute(xaml + "Name") == "ProfileReadinessLed");
        Assert.Single(pdaMain.Descendants(presentation + "Button"), b => (string?)b.Attribute(xaml + "Name") == "PageStatusButton");
        Assert.Single(drawer.Descendants(presentation + "TextBox"), t => (string?)t.Attribute(xaml + "Name") == "ProfileFilterBox");
        var drawerActions = Assert.Single(drawer.Descendants(presentation + "Border"), b => (string?)b.Attribute(xaml + "Name") == "ProfileActions");
        Assert.Equal("{DynamicResource ModActionCapsuleBackgroundBrush}", (string?)drawerActions.Attribute("Background"));

        foreach (var theme in new[] { pdaTheme, newPdaTheme })
        {
            Assert.Contains(theme.Descendants(presentation + "LinearGradientBrush"), b =>
                (string?)b.Attribute(xaml + "Key") == "ModActionCapsuleBackgroundBrush");
            Assert.Contains(theme.Descendants(presentation + "LinearGradientBrush"), b =>
                (string?)b.Attribute(xaml + "Key") == "ModActionCapsuleBorderBrush");
            Assert.Contains(theme.Descendants(presentation + "LinearGradientBrush"), b =>
                (string?)b.Attribute(xaml + "Key") == "ModActionCapsuleSheenBrush");
            Assert.Contains(theme.Descendants(presentation + "LinearGradientBrush"), b =>
                (string?)b.Attribute(xaml + "Key") == "PdaGlassButtonHoverBackgroundBrush");
        }

        var profile = new StalkerModLauncher.Models.ModProfile { Name = "Anomaly", LaunchBackendKind = StalkerModLauncher.Models.LaunchBackendKind.VirtualFileSystem };
        Assert.Contains("USVFS", profile.DrawerSummary);
        Assert.Contains("0", profile.DrawerSummary);
        profile.Mods.Add(new StalkerModLauncher.Models.ModEntry { Name = "Patch" });
        Assert.Contains("1", profile.DrawerSummary);
        profile.IsStandalone = true;
        Assert.DoesNotContain("USVFS", profile.DrawerSummary);

        var pdaSettings = LoadProjectXaml("Views", "Controls", "PdaProfileSettingsView.xaml");
        var discordPanel = Assert.Single(pdaSettings.Descendants(presentation + "Border"), b => (string?)b.Attribute(xaml + "Name") == "DiscordSetting");
        var discordCheckBox = Assert.Single(discordPanel.Descendants(presentation + "CheckBox"));
        Assert.Equal("{Binding IsDiscordStatusEnabled}", (string?)discordCheckBox.Attribute("IsChecked"));
        Assert.Equal("{StaticResource ProfileStandaloneCheckBoxStyle}", (string?)discordCheckBox.Attribute("Style"));
        Assert.Empty(discordPanel.Descendants(presentation + "ToggleButton"));

        var pdaCreation = LoadProjectXaml("Views", "Controls", "PdaProfileCreationView.xaml");
        Assert.Single(pdaCreation.Descendants(presentation + "Border"), b => (string?)b.Attribute(xaml + "Name") == "StepperPill");
        Assert.Contains("PdaCreationAccentCardStyle", pdaCreation.ToString());
        Assert.Contains("PdaCreationPrimaryGlassButtonStyle", pdaCreation.ToString());
    }

    private static Grid CreateThemeHost()
    {
        var host = new Grid { Width = 600, Height = 480 };
        host.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/CORDON;component/Themes/Palette.xaml", UriKind.RelativeOrAbsolute)
        });
        host.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/CORDON;component/Themes/SharedStyles.xaml", UriKind.RelativeOrAbsolute)
        });
        return host;
    }

    private static Grid CreatePdaThemeHost(bool useNewTheme = false)
    {
        var host = new Grid { Width = 908, Height = 521 };
        host.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri(
                useNewTheme
                    ? "/CORDON;component/Themes/NewPdaTheme.xaml"
                    : "/CORDON;component/Themes/PdaTheme.xaml",
                UriKind.RelativeOrAbsolute)
        });
        return host;
    }

    private static XDocument LoadProjectXaml(params string[] parts)
    {
        return XDocument.Load(FindProjectFile(parts));
    }

    private static string LoadProjectText(params string[] parts)
    {
        return File.ReadAllText(FindProjectFile(parts));
    }

    private static string FindProjectFile(string[] parts)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            var projectRoot = Path.Combine(directory.FullName, "src", "StalkerModLauncher");
            if (File.Exists(Path.Combine(projectRoot, "StalkerModLauncher.csproj")))
            {
                return Path.Combine([projectRoot, .. parts]);
            }
        }

        throw new DirectoryNotFoundException("StalkerModLauncher project root was not found.");
    }
}
