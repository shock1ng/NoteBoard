using System.Linq;
using Windows.System;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;

namespace JohnnyboardPdf
{
    public sealed partial class MainPage
    {
        private bool editorFullScreen;
        private bool fullScreenRestoreProjectsVisible;
        private InkDockEdge fullScreenRestoreDockEdge;
        private bool fullScreenStateSaved;
        private bool creativeQuickTools;

        private bool HasEditingWorkspace => showingPdf || creativeCanvas != null;

        private void SetCreativeQuickTools(bool enabled)
        {
            if (creativeQuickTools == enabled)
                return;

            creativeQuickTools = enabled;
            QuickTools.Close();
            QuickTools.SetCreativeMode(enabled);
            if (enabled)
                SyncCreativeRadialPresets();
            else
                QuickTools.SetTools(toolPresets, tool == activePreset.Command ? activePreset.Id : null);
            SetDockLayout();
        }

        private void SyncCreativeRadialPresets()
        {
            var presets = creativeCanvas.RadialPresets;
            var eraser = creativeCanvas.GetRadialPreset(RadialInkCommand.Eraser);
            if (eraser != null)
                presets = presets.Concat(new[] { eraser }).ToArray();
            QuickTools.SetTools(presets, creativeCanvas.ActiveRadialPresetId);
        }

        private void CreativeToolState_Changed(object sender, System.EventArgs e)
        {
            LayoutCreativeTools();
            if (creativeQuickTools)
            {
                SyncCreativeRadialPresets();
                RefreshCreativeToolActions();
            }
        }

        private void RefreshCreativeToolActions()
        {
            if (creativeCanvas == null || busy)
                return;

            TopUndo.IsEnabled = creativeCanvas.CanUndo;
            TopRedo.IsEnabled = creativeCanvas.CanRedo;
            if (creativeQuickTools)
                QuickTools.SetState(creativeCanvas.ActiveRadialTool, true, creativeCanvas.CanUndo, creativeCanvas.CanRedo);
        }

        private void FullScreen_Click(object sender, RoutedEventArgs e)
        {
            var view = ApplicationView.GetForCurrentView();
            if (view.IsFullScreenMode || editorFullScreen)
            {
                ExitEditorFullScreen();
                return;
            }

            if (!HasEditingWorkspace || busy)
                return;

            if (!view.TryEnterFullScreenMode())
                return;

            fullScreenRestoreProjectsVisible = projectsVisible;
            fullScreenRestoreDockEdge = InkDock.Edge;
            fullScreenStateSaved = true;
            editorFullScreen = true;
            projectsVisible = false;
            SetProjectsLayout();
            InkDock.Edge = InkDockEdge.Top;
            UpdateFullScreenChrome();
            SetDockLayout();
            UpdateControls();
        }

        private void FullScreen_Invoked(KeyboardAccelerator sender,
            Windows.UI.Xaml.Input.KeyboardAcceleratorInvokedEventArgs e)
        {
            FullScreen_Click(sender, null);
            e.Handled = true;
        }

        private void Editor_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key != VirtualKey.Escape)
                return;

            if (editorFullScreen)
            {
                QuickTools.Close();
                InkSettingsFlyout.Hide();
                ExitEditorFullScreen();
                e.Handled = true;
            }
            else if (QuickTools.TryHandleEscape())
            {
                e.Handled = true;
            }
        }

        private void ExitEditorFullScreen()
        {
            var view = ApplicationView.GetForCurrentView();
            if (view.IsFullScreenMode)
                view.ExitFullScreenMode();

            editorFullScreen = false;
            if (fullScreenStateSaved)
            {
                projectsVisible = fullScreenRestoreProjectsVisible;
                InkDock.Edge = fullScreenRestoreDockEdge;
            }

            fullScreenStateSaved = false;
            SetProjectsLayout();
            SetDockLayout();
            UpdateFullScreenChrome();
            UpdateControls();
        }

        private void UpdateFullScreenChrome()
        {
            // The creative title strip is intentionally removed from the workspace;
            // the project title already lives in the app chrome above it.
            CreativeHeader.Visibility = Visibility.Collapsed;
            ChromeBand.Visibility = editorFullScreen ? Visibility.Collapsed : Visibility.Visible;
            ExitFullScreenButton.Visibility = editorFullScreen ? Visibility.Visible : Visibility.Collapsed;

            if (FullScreenGlyph != null)
            {
                FullScreenGlyph.Glyph = editorFullScreen ? "\uE73F" : "\uE740";
                AutomationProperties.SetName(FullScreenButton, editorFullScreen ? "退出全屏" : "进入全屏");
                ToolTipService.SetToolTip(FullScreenButton, editorFullScreen ? "退出全屏" : "进入全屏");
            }

            if (coreTitleBar != null)
            {
                TitleBarChrome.Visibility = editorFullScreen
                    ? Visibility.Collapsed
                    : coreTitleBar.IsVisible ? Visibility.Visible : Visibility.Collapsed;
            }
        }
    }
}
