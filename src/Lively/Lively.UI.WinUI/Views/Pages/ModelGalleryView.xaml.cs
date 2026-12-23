using Lively.Common.Services;
using Lively.Models;
using Lively.UI.WinUI.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Web.WebView2.Core;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Windows.Storage.Pickers;
using Windows.System;

namespace Lively.UI.WinUI.Views.Pages
{
    public sealed partial class ModelGalleryView : Page
    {
        private const string ModelHost = "models.local";
        private const string ModelViewerHtml = """
            <!doctype html>
            <html>
            <head>
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <script type="module" src="https://ajax.googleapis.com/ajax/libs/model-viewer/4.0.0/model-viewer.min.js"></script>
              <style>
                html, body { width: 100%; height: 100%; margin: 0; overflow: hidden; background: #17191e; }
                model-viewer { width: 100%; height: 100%; background: #17191e; }
              </style>
            </head>
            <body>
              <model-viewer id="model" camera-controls auto-rotate shadow-intensity="1"></model-viewer>
              <script>
                const viewer = document.getElementById('model');
                const post = message => window.chrome.webview.postMessage(message);
                let pendingModel = null;
                const applyPendingModel = () => {
                  if (!pendingModel || !customElements.get('model-viewer')) return;
                  viewer.pause();
                  viewer.removeAttribute('src');
                  viewer.alt = pendingModel.title;
                  viewer.src = pendingModel.src;
                };
                customElements.whenDefined('model-viewer').then(() => {
                  clearTimeout(viewerLoadTimeout);
                  post({ type: 'viewer-ready' });
                  applyPendingModel();
                });
                const viewerLoadTimeout = setTimeout(() => post({ type: 'viewer-unavailable' }), 10000);
                window.setModel = (src, title) => {
                  pendingModel = { src, title };
                  applyPendingModel();
                };
                window.clearModel = () => {
                  pendingModel = null;
                  if (!customElements.get('model-viewer')) return;
                  viewer.pause();
                  viewer.removeAttribute('src');
                };
                window.setAnimation = name => {
                  viewer.animationName = name;
                  viewer.play();
                  post({ type: 'animation-state', playing: true });
                };
                window.toggleAnimation = name => {
                  if (viewer.paused) {
                    if (name) viewer.animationName = name;
                    viewer.play();
                  } else {
                    viewer.pause();
                  }
                  post({ type: 'animation-state', playing: !viewer.paused });
                };
                viewer.addEventListener('load', () => {
                  const animations = viewer.availableAnimations;
                  if (animations.length) {
                    viewer.animationName = animations[0];
                    viewer.play();
                  }
                  post({ type: 'model-loaded', animations, playing: animations.length > 0 });
                });
                viewer.addEventListener('error', () => post({ type: 'model-error' }));
                document.addEventListener('keydown', event => {
                  if (event.key.toLowerCase() === 'j' && !event.repeat) {
                    post({ type: 'toggle-fullscreen' });
                    event.preventDefault();
                  }
                });
              </script>
            </body>
            </html>
            """;

        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();
        private readonly IUserSettingsClient userSettings;
        private readonly ObservableCollection<ModelFile> models = [];
        private readonly List<ModelFile> allModels = [];
        private Timer refreshTimer;
        private FileSystemWatcher folderWatcher;
        private ModelFile selectedModel;
        private bool viewerReady;
        private string viewerUnavailableTitle;
        private string viewerUnavailableMessage;
        private bool isFullscreen;
        private bool isUpdatingModels;
        private bool isUpdatingAnimations;

        public ModelGalleryView()
        {
            InitializeComponent();
            userSettings = App.Services.GetRequiredService<IUserSettingsClient>();
            ModelsList.ItemsSource = models;
            SetCollectionFolder(userSettings.Settings.ModelGalleryFolderPath);
            refreshTimer = new Timer(_ => DispatcherQueue.TryEnqueue(RefreshModels), null, Timeout.Infinite, Timeout.Infinite);
        }

        private async void Page_Loaded(object sender, RoutedEventArgs e)
        {
            Root.Focus(FocusState.Programmatic);
            refreshTimer ??= new Timer(_ => DispatcherQueue.TryEnqueue(RefreshModels), null, Timeout.Infinite, Timeout.Infinite);
            await InitializeModelViewerAsync();
            ConfigureFolderWatcher();
            RefreshModels();
        }

        private void Page_Unloaded(object sender, RoutedEventArgs e)
        {
            StopFolderWatcher();
            refreshTimer?.Dispose();
            refreshTimer = null;
            if (isFullscreen)
                SetFullscreen(false);
            ModelViewer.Close();
        }

        private async System.Threading.Tasks.Task InitializeModelViewerAsync()
        {
            if (!Lively.UI.Shared.Helpers.WebViewUtil.IsWebView2Available())
            {
                SetViewerUnavailable("WebView2 is required", "Install Microsoft WebView2 Runtime to preview 3D models.");
                return;
            }

            try
            {
                await ModelViewer.EnsureCoreWebView2Async();
                ModelViewer.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = false;
                ModelViewer.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                ModelViewer.CoreWebView2.WebMessageReceived += CoreWebView2_WebMessageReceived;
                ModelViewer.NavigateToString(ModelViewerHtml);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Failed to initialize the model gallery viewer.");
                SetViewerUnavailable("The 3D preview could not start", ex.Message);
            }
        }

        private void ModelViewer_NavigationCompleted(WebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (!args.IsSuccess)
            {
                SetViewerUnavailable("The 3D preview could not load", $"WebView2 reported: {args.WebErrorStatus}.");
                return;
            }

            if (selectedModel is not null)
                ShowModel(selectedModel);
        }

        private void ModelViewer_CoreWebView2Initialized(WebView2 sender, CoreWebView2InitializedEventArgs args)
        {
            if (args.Exception is not null)
                SetViewerUnavailable("The 3D preview could not start", args.Exception.Message);
        }

        private void CoreWebView2_WebMessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
        {
            try
            {
                using var message = JsonDocument.Parse(args.WebMessageAsJson);
                var root = message.RootElement;
                if (!root.TryGetProperty("type", out var typeElement) || typeElement.ValueKind != JsonValueKind.String)
                    return;

                switch (typeElement.GetString())
                {
                    case "viewer-ready":
                        viewerReady = true;
                        viewerUnavailableTitle = null;
                        viewerUnavailableMessage = null;
                        if (selectedModel is not null)
                            ShowModel(selectedModel);
                        break;
                    case "viewer-unavailable":
                        viewerReady = false;
                        SetViewerUnavailable("The model viewer could not load", "Check your internet connection and try again.");
                        break;
                    case "toggle-fullscreen":
                        ToggleFullscreen();
                        break;
                    case "model-loaded":
                        HandleModelLoaded(root);
                        break;
                    case "model-error":
                        SetStatus("This model could not be loaded", "Check that the model and its referenced files are present in the collection folder.");
                        break;
                    case "animation-state":
                        if (root.TryGetProperty("playing", out var playingElement)
                            && (playingElement.ValueKind == JsonValueKind.True || playingElement.ValueKind == JsonValueKind.False))
                            SetAnimationPlaying(playingElement.GetBoolean());
                        break;
                }
            }
            catch (JsonException ex)
            {
                Logger.Warn(ex, "Ignoring an invalid message from the model viewer.");
            }
        }

        private void HandleModelLoaded(JsonElement message)
        {
            isUpdatingAnimations = true;
            AnimationSelector.Items.Clear();
            if (message.TryGetProperty("animations", out var animations)
                && animations.ValueKind == JsonValueKind.Array)
            {
                foreach (var animation in animations.EnumerateArray())
                {
                    if (animation.ValueKind == JsonValueKind.String && animation.GetString() is { Length: > 0 } name)
                        AnimationSelector.Items.Add(name);
                }
            }

            AnimationSelector.SelectedIndex = AnimationSelector.Items.Count > 0 ? 0 : -1;
            isUpdatingAnimations = false;

            var hasAnimations = AnimationSelector.Items.Count > 0;
            AnimationControls.Visibility = hasAnimations ? Visibility.Visible : Visibility.Collapsed;
            AnimationStatusText.Text = hasAnimations
                ? $"{AnimationSelector.Items.Count} animation{(AnimationSelector.Items.Count == 1 ? string.Empty : "s")} - Drag to orbit, scroll to zoom"
                : "Interactive preview - Drag to orbit, scroll to zoom";
            if (message.TryGetProperty("playing", out var playingElement)
                && (playingElement.ValueKind == JsonValueKind.True || playingElement.ValueKind == JsonValueKind.False))
                SetAnimationPlaying(playingElement.GetBoolean());
            StatusPanel.Visibility = Visibility.Collapsed;
        }

        private async void BrowseFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var picker = new FolderPicker();
                picker.FileTypeFilter.Add("*");
                picker.SetOwnerWindow(App.Services.GetRequiredService<MainWindow>());

                var folder = await picker.PickSingleFolderAsync();
                if (folder is null)
                    return;

                userSettings.Settings.ModelGalleryFolderPath = folder.Path;
                userSettings.Save<SettingsModel>();
                SetCollectionFolder(folder.Path);
                ConfigureFolderWatcher();
                RefreshModels();
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Failed to select a model collection folder.");
                SetStatus("Could not open that folder", ex.Message);
            }
        }

        private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshModels();

        private void ModelSearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyModelFilter();

        private void ModelsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (isUpdatingModels)
                return;

            selectedModel = ModelsList.SelectedItem as ModelFile;
            if (selectedModel is not null)
                ShowModel(selectedModel);
        }

        private void AnimationSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (isUpdatingAnimations || AnimationSelector.SelectedItem is not string animation || !viewerReady)
                return;

            var script = $"setAnimation({JsonSerializer.Serialize(animation)});";
            _ = ModelViewer.CoreWebView2?.ExecuteScriptAsync(script);
        }

        private void PlayPauseButton_Click(object sender, RoutedEventArgs e)
        {
            if (!viewerReady || AnimationSelector.SelectedItem is not string animation)
                return;

            var script = $"toggleAnimation({JsonSerializer.Serialize(animation)});";
            _ = ModelViewer.CoreWebView2?.ExecuteScriptAsync(script);
        }

        private void Page_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.J)
            {
                ToggleFullscreen();
                e.Handled = true;
            }
            else if (e.Key == VirtualKey.Escape && isFullscreen)
            {
                SetFullscreen(false);
                e.Handled = true;
            }
        }

        private void ToggleFullscreen() => SetFullscreen(!isFullscreen);

        private void SetFullscreen(bool enabled)
        {
            if (isFullscreen == enabled)
                return;

            isFullscreen = enabled;
            Toolbar.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
            ModelListPanel.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
            ModelListColumn.Width = enabled ? new GridLength(0) : new GridLength(300);
            Root.Margin = enabled ? new Thickness(0) : new Thickness(28, 20, 28, 20);
            ContentLayout.ColumnSpacing = enabled ? 0 : 18;
            PreviewPanel.RowSpacing = enabled ? 0 : 12;
            ModelDetails.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
            App.Services.GetRequiredService<MainWindow>().SetModelGalleryFullscreen(enabled);
            if (!enabled)
                Root.Focus(FocusState.Programmatic);
        }

        private void ConfigureFolderWatcher()
        {
            StopFolderWatcher();
            var folder = userSettings.Settings.ModelGalleryFolderPath;
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                return;

            try
            {
                folderWatcher = new FileSystemWatcher(folder)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite,
                    EnableRaisingEvents = false
                };
                folderWatcher.Created += FolderWatcher_Changed;
                folderWatcher.Deleted += FolderWatcher_Changed;
                folderWatcher.Changed += FolderWatcher_Changed;
                folderWatcher.Renamed += FolderWatcher_Renamed;
                folderWatcher.Error += FolderWatcher_Error;
                folderWatcher.EnableRaisingEvents = true;
            }
            catch (Exception ex)
            {
                Logger.Error(ex, $"Failed to watch model folder {folder}.");
                SetStatus("Could not monitor the collection folder", ex.Message);
            }
        }

        private void StopFolderWatcher()
        {
            if (folderWatcher is null)
                return;

            folderWatcher.EnableRaisingEvents = false;
            folderWatcher.Dispose();
            folderWatcher = null;
        }

        private void FolderWatcher_Changed(object sender, FileSystemEventArgs e) => ScheduleRefresh();
        private void FolderWatcher_Renamed(object sender, RenamedEventArgs e) => ScheduleRefresh();

        private void FolderWatcher_Error(object sender, ErrorEventArgs e)
        {
            Logger.Error(e.GetException(), "The model gallery folder watcher failed.");
            ScheduleRefresh();
        }

        private void ScheduleRefresh() => refreshTimer?.Change(400, Timeout.Infinite);

        private void RefreshModels()
        {
            var folder = userSettings.Settings.ModelGalleryFolderPath;
            SetCollectionFolder(folder);
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            {
                allModels.Clear();
                selectedModel = null;
                ApplyModelFilter();
                SetStatus("Choose a collection folder", "Select a folder containing .glb or .gltf models to build your 3D collection.");
                return;
            }

            try
            {
                var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                    .Where(path => Path.GetExtension(path).Equals(".gltf", StringComparison.OrdinalIgnoreCase)
                        || Path.GetExtension(path).Equals(".glb", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .Select(path =>
                    {
                        var relativePath = Path.GetRelativePath(folder, path);
                        var directory = Path.GetDirectoryName(relativePath);
                        var location = string.IsNullOrEmpty(directory)
                            ? Path.GetExtension(path).TrimStart('.').ToUpperInvariant()
                            : $"{directory} - {Path.GetExtension(path).TrimStart('.').ToUpperInvariant()}";
                        return new ModelFile(path, Path.GetFileNameWithoutExtension(path), location);
                    })
                    .ToList();

                var previousPath = selectedModel?.Path;
                allModels.Clear();
                allModels.AddRange(files);
                selectedModel = allModels.FirstOrDefault(model => model.Path.Equals(previousPath, StringComparison.OrdinalIgnoreCase));
                ApplyModelFilter();

                if (selectedModel is not null && models.Contains(selectedModel))
                {
                    ModelsList.SelectedItem = selectedModel;
                    ShowModel(selectedModel);
                }
                else if (files.Count == 0)
                {
                    SetStatus("Your collection is empty", "Add .glb or .gltf models to this folder, then refresh to see them here.");
                }
                else if (models.Count == 0)
                {
                    SetStatus("No models match your search", "Try another name or clear the search field.");
                }
                else
                {
                    SetStatus("Choose a model to preview", "Select a model from your collection to orbit, zoom, and play its animations.");
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex, $"Failed to scan model folder {folder}.");
                SetStatus("Could not read the collection folder", ex.Message);
            }
        }

        private void ApplyModelFilter()
        {
            var query = ModelSearchBox.Text?.Trim();
            var filtered = string.IsNullOrEmpty(query)
                ? allModels
                : allModels.Where(model => model.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || model.LocationLabel.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

            isUpdatingModels = true;
            models.Clear();
            foreach (var model in filtered)
                models.Add(model);

            if (selectedModel is not null && models.Contains(selectedModel))
                ModelsList.SelectedItem = selectedModel;
            else
            {
                selectedModel = null;
                ModelsList.SelectedItem = null;
                SelectedModelTitle.Text = "No model selected";
                AnimationControls.Visibility = Visibility.Collapsed;
                AnimationStatusText.Text = "Choose a model from your collection";
                _ = ModelViewer.CoreWebView2?.ExecuteScriptAsync("clearModel();");
                if (allModels.Count == 0)
                    SetStatus("Your collection is empty", "Add .glb or .gltf models to this folder, then refresh to see them here.");
                else if (filtered.Count == 0)
                    SetStatus("No models match your search", "Try another name or clear the search field.");
                else
                    SetStatus("Choose a model to preview", "Select a model from your collection to orbit, zoom, and play its animations.");
            }
            isUpdatingModels = false;
            ModelCountText.Text = string.IsNullOrEmpty(query)
                ? $"{allModels.Count} model{(allModels.Count == 1 ? string.Empty : "s")}"
                : $"{filtered.Count} of {allModels.Count} models";
        }

        private void ShowModel(ModelFile model)
        {
            selectedModel = model;
            SelectedModelTitle.Text = model.DisplayName;
            AnimationStatusText.Text = "Loading model...";
            AnimationControls.Visibility = Visibility.Collapsed;
            if (viewerUnavailableTitle is not null)
            {
                SetStatus(viewerUnavailableTitle, viewerUnavailableMessage);
                return;
            }
            SetStatus("Loading model", "Preparing the interactive preview...");
            if (ModelViewer.CoreWebView2 is null)
                return;

            try
            {
                ModelViewer.CoreWebView2.ClearVirtualHostNameToFolderMapping(ModelHost);
                ModelViewer.CoreWebView2.SetVirtualHostNameToFolderMapping(
                    ModelHost,
                    userSettings.Settings.ModelGalleryFolderPath,
                    CoreWebView2HostResourceAccessKind.Allow);

                var relativePath = Path.GetRelativePath(userSettings.Settings.ModelGalleryFolderPath, model.Path);
                var escapedPath = string.Join("/", relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Select(Uri.EscapeDataString));
                var modelUri = $"https://{ModelHost}/{escapedPath}";
                var script = $"setModel({JsonSerializer.Serialize(modelUri)}, {JsonSerializer.Serialize(model.DisplayName)});";
                _ = ModelViewer.CoreWebView2.ExecuteScriptAsync(script);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, $"Failed to load model {model.Path}.");
                SetStatus("Could not load the selected model", ex.Message);
            }
        }

        private void SetAnimationPlaying(bool playing)
        {
            PlayPauseIcon.Glyph = playing ? "\uE769" : "\uE768";
        }

        private void SetCollectionFolder(string folder)
        {
            FolderPathText.Text = folder ?? string.Empty;
        }

        private void SetStatus(string title, string message)
        {
            StatusTitle.Text = title;
            StatusText.Text = message;
            StatusPanel.Visibility = Visibility.Visible;
        }

        private void SetViewerUnavailable(string title, string message)
        {
            viewerUnavailableTitle = title;
            viewerUnavailableMessage = message;
            SetStatus(title, message);
        }

        private sealed record ModelFile(string Path, string DisplayName, string LocationLabel);
    }
}
