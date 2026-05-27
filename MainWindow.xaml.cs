using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Newtonsoft.Json.Linq;
using OBSWebSocket5;
using OBSWebSocket5.Frames;
using OBSWebSocket5.Enum;

namespace ObsClearVstDemo;

/// <summary>
/// Interaction logic for the OBS Clear VST controller demo.
/// </summary>
/// <remarks>
/// The window demonstrates the complete controller flow: connect to OBS WebSocket,
/// discover sources with Clear VST filters, decode Clear's base64 chunk, update one
/// XML parameter, write the chunk back to OBS, and reload the live filter instance.
/// </remarks>
public partial class MainWindow : Window
{
    /// <summary>
    /// The maximum amount of time the demo waits for an OBS WebSocket connection attempt.
    /// </summary>
    private static readonly TimeSpan CONNECT_TIMEOUT = TimeSpan.FromSeconds(6);

    private OBSWebSocket _obs = new();
    private readonly ObservableCollection<SceneViewModel> _scenes = [];
    private readonly ObservableCollection<ClearVstFilterViewModel> _clearFilters = [];
    private readonly ObservableCollection<ClearVstControlGroupViewModel> _groups = [];
    private bool _isConnected;
    private bool _isLoadingSelection;
    private ClearVstFilterViewModel? _selectedFilter;
    private readonly DispatcherTimer _parameterUpdateTimer;
    private ClearVstParameterViewModel? _pendingParameterUpdate;

    /// <summary>
    /// Creates the main demo window and wires WPF item sources to the backing collections.
    /// </summary>
    public MainWindow()
    {
        InitializeComponent();
        ScenesListBox.ItemsSource = _scenes;
        ClearSourcesListBox.ItemsSource = _clearFilters;
        GroupItemsControl.ItemsSource = _groups;
        _parameterUpdateTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _parameterUpdateTimer.Tick += ParameterUpdateTimer_Tick;
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isConnected)
        {
            await DisconnectAsync().ConfigureAwait(true);
            return;
        }

        await ConnectAsync().ConfigureAwait(true);
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await ScanObsAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// Connects to OBS WebSocket using the URL/password from the UI and scans immediately after connection.
    /// </summary>
    private async Task ConnectAsync()
    {
        SetBusy(true, "Connecting to OBS...");
        OBSWebSocket? candidate = null;
        try
        {
            if (!Uri.TryCreate(UrlTextBox.Text.Trim(), UriKind.Absolute, out Uri? obs_uri) || obs_uri.Scheme is not "ws" and not "wss")
            {
                StatusTextBlock.Text = "Connect failed: enter a valid OBS WebSocket URL, such as ws://127.0.0.1:4455.";
                ConnectionStatusTextBlock.Text = "Disconnected";
                return;
            }

            OBSWebSocketAuth auth = string.IsNullOrWhiteSpace(PasswordBox.Password)
                ? new OBSWebSocketAuthNone()
                : new OBSWebSocketAuthPassword(PasswordBox.Password);

            candidate = new OBSWebSocket();
            await candidate.ConnectAsync(obs_uri, auth).WaitAsync(CONNECT_TIMEOUT).ConfigureAwait(true);
            _obs.Dispose();
            _obs = candidate;
            candidate = null;
            await _obs.Dispatcher.NotifyAsync(new ReidentifyFrameData { EventSubscriptions = EventSubscription.None }).ConfigureAwait(true);
            _isConnected = true;
            ConnectButton.Content = "Disconnect";
            RefreshButton.IsEnabled = true;
            ConnectionStatusTextBlock.Text = "Connected";

            //Scan scenes/sources
            await ScanObsAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = $"Connect failed: {GetConnectErrorMessage(ex)}";
            ConnectionStatusTextBlock.Text = "Disconnected";
            _isConnected = false;
        }
        finally
        {
            candidate?.Dispose();
            SetBusy(false);
        }
    }

    /// <summary>
    /// Disconnects from OBS and clears all scene, source, and selected-filter state.
    /// </summary>
    private async Task DisconnectAsync()
    {
        SetBusy(true, "Disconnecting...");
        try
        {
            await Task.CompletedTask.ConfigureAwait(true);
            _obs.Dispose();
            _obs = new OBSWebSocket();
        }
        catch
        {
        }
        finally
        {
            _isConnected = false;
            ConnectButton.Content = "Connect";
            RefreshButton.IsEnabled = false;
            ConnectionStatusTextBlock.Text = "Disconnected";
            _scenes.Clear();
            _clearFilters.Clear();
            ClearSelection();
            SetBusy(false, "Disconnected.");
        }
    }

    /// <summary>
    /// Scans OBS scenes, builds a unique source list, then queries each source for Clear VST filters.
    /// </summary>
    /// <remarks>
    /// OBS stores filters on sources, not scenes. The scene scan is used to discover every source and
    /// remember which scenes contain that source for display.
    /// </remarks>
    private async Task ScanObsAsync()
    {
        if (!_isConnected)
        {
            return;
        }

        SetBusy(true, "Scanning scenes, sources, and filters...");
        _scenes.Clear();
        _clearFilters.Clear();
        ClearSelection();

        try
        {
            // Get all sceneds.  We're collecting sources from these scenes.
            var scene_response = await _obs.ScenesRequests.GetSceneListAsync().ConfigureAwait(true);
            Dictionary<string, HashSet<string>> source_scenes = new(StringComparer.OrdinalIgnoreCase);

            foreach (JToken scene in scene_response.Scenes)
            {
                string scene_name = scene.Value<string>("sceneName") ?? string.Empty;
                if (string.IsNullOrWhiteSpace(scene_name))
                {
                    continue;
                }

                _scenes.Add(new SceneViewModel(scene_name, scene_name == scene_response.CurrentProgramSceneName));
                var items_response = await _obs.SceneItemsRequests.GetSceneItemListAsync(scene_name).ConfigureAwait(true);
                foreach (JToken item in items_response.SceneItems)
                {
                    string source_name = item.Value<string>("sourceName") ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(source_name))
                    {
                        continue;
                    }

                    if (!source_scenes.TryGetValue(source_name, out HashSet<string>? scenes))
                    {
                        scenes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        source_scenes[source_name] = scenes;
                    }

                    scenes.Add(scene_name);
                }
            }

            foreach ((string source_name, HashSet<string> scenes) in source_scenes.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase))
            {
                // We're scanning the sources for VST filters now
                await AddClearVstFiltersForSourceAsync(source_name, scenes).ConfigureAwait(true);
            }

            StatusTextBlock.Text = _clearFilters.Count == 0
                ? "Connected. No source filters with Clear-style XML chunk data were found."
                : $"Connected. Found {_clearFilters.Count} Clear-style VST filter(s).";
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = $"Scan failed: {ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>
    /// Queries one OBS source for filters and adds filters whose settings contain a Clear-compatible chunk.
    /// </summary>
    /// <param name="sourceName">The OBS source name to inspect.</param>
    /// <param name="scenes">The scenes where this source was found.</param>
    private async Task AddClearVstFiltersForSourceAsync(string sourceName, HashSet<string> scenes)
    {
        try
        {
            var filters_response = await _obs.FiltersRequests.GetSourceFilterListAsync(sourceName).ConfigureAwait(true);
            foreach (JToken filter in filters_response.Filters)
            {
                string filter_name = filter.Value<string>("filterName") ?? string.Empty;
                string filter_kind = filter.Value<string>("filterKind") ?? string.Empty;
                bool enabled = filter.Value<bool?>("filterEnabled") ?? false;
                JObject settings = filter["filterSettings"] as JObject ?? new JObject();

                // Quick check to look to see if probably is the VST 2.0 filter
                if (!LooksLikeVstFilter(filter_kind, settings))
                {
                    continue;
                }

                // I'm using trycreate here to pull out the data_chunk value and if one suceeds in decoding, we're good.
                // continue goes onto the next filter.
                if (!ClearVstChunk.TryCreate(settings, out ClearVstChunk? chunk))
                {
                    continue;
                }

                _clearFilters.Add(new ClearVstFilterViewModel(sourceName, filter_name, filter_kind, enabled, scenes.OrderBy(item => item).ToArray(), settings, chunk!));
            }
        }
        catch
        {
            // Some OBS source types cannot be queried for filters. 
        }
    }

    /// <summary>
    /// Performs a fast candidate check before attempting to decode a filter as Clear.
    /// </summary>
    /// <param name="filterKind">The OBS filter kind.</param>
    /// <param name="settings">The OBS filter settings object.</param>
    /// <returns><see langword="true" /> if the filter is worth attempting to parse as a VST chunk.</returns>
    private static bool LooksLikeVstFilter(string filterKind, JObject settings)
    {
        return filterKind.Contains("vst", StringComparison.OrdinalIgnoreCase)
            || settings.Property("plugin_path", StringComparison.OrdinalIgnoreCase) is not null
            || settings.Property("chunk_data", StringComparison.OrdinalIgnoreCase) is not null
            || settings.Property("data_chunk", StringComparison.OrdinalIgnoreCase) is not null;
    }

    private void ClearSourcesListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        LoadSelectedFilter(ClearSourcesListBox.SelectedItem as ClearVstFilterViewModel);
    }

    /// <summary>
    /// Loads the selected Clear filter into grouped UI controls.
    /// </summary>
    /// <param name="filter">The source/filter selection, or <see langword="null" /> to clear the UI.</param>
    private void LoadSelectedFilter(ClearVstFilterViewModel? filter)
    {
        _isLoadingSelection = true;
        try
        {
            _selectedFilter = filter;
            _groups.Clear();
            if (filter is null)
            {
                ClearSelection();
                return;
            }

            SelectedFilterTitleTextBlock.Text = $"{filter.SourceName} / {filter.FilterName}";
            SelectedFilterMetaTextBlock.Text = $"{filter.Kind} | Scenes: {filter.SceneSummary}";
            double? mono_stereo = filter.Chunk.GetParameterValue("monoStereo");
            StereoCheckBox.IsEnabled = mono_stereo.HasValue;
            StereoCheckBox.Visibility = mono_stereo.HasValue ? Visibility.Visible : Visibility.Collapsed;
            StereoCheckBox.IsChecked = mono_stereo >= 0.5;

            foreach (ClearVstParameter parameter in filter.Chunk.Parameters.Where(item => !string.Equals(item.Id, "monoStereo", StringComparison.Ordinal)))
            {
                ClearVstParameterViewModel view_model = new(parameter);
                GetOrCreateGroup(view_model.GroupName).Add(view_model);
            }

            StatusTextBlock.Text = $"Loaded {filter.SourceName} / {filter.FilterName}.";
        }
        finally
        {
            _isLoadingSelection = false;
        }
    }

    /// <summary>
    /// Clears the selected-filter details panel.
    /// </summary>
    private void ClearSelection()
    {
        _selectedFilter = null;
        SelectedFilterTitleTextBlock.Text = "Select a Clear VST source.";
        SelectedFilterMetaTextBlock.Text = string.Empty;
        StereoCheckBox.IsEnabled = false;
        StereoCheckBox.IsChecked = false;
        StereoCheckBox.Visibility = Visibility.Collapsed;
        _groups.Clear();
    }
    

    // Parameter event handlers from the UI.
    private async void StereoCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingSelection || _selectedFilter is null)
        {
            return;
        }

        await UpdateSelectedParameterAsync("monoStereo", StereoCheckBox.IsChecked == true ? 1.0 : 0.0).ConfigureAwait(true);
    }

    private async void ParameterSlider_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ClearVstParameterViewModel parameter)
        {
            _parameterUpdateTimer.Stop();
            await UpdateSelectedParameterAsync(parameter.Id, parameter.Value).ConfigureAwait(true);
        }
    }

    private async void ToggleCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingSelection || _selectedFilter is null || sender is not CheckBox check_box || check_box.DataContext is not ClearVstParameterViewModel parameter)
        {
            return;
        }

        double value = check_box.IsChecked == true ? 1.0 : 0.0;
        parameter.Value = value;
        await UpdateSelectedParameterAsync(parameter.Id, value).ConfigureAwait(true);
    }

    private void ParameterSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isLoadingSelection || (sender as FrameworkElement)?.DataContext is not ClearVstParameterViewModel parameter)
        {
            return;
        }

        _pendingParameterUpdate = parameter;
        _parameterUpdateTimer.Stop();
        _parameterUpdateTimer.Start();
    }

    private async void ParameterUpdateTimer_Tick(object? sender, EventArgs e)
    {
        _parameterUpdateTimer.Stop();
        if (_pendingParameterUpdate is ClearVstParameterViewModel parameter)
        {
            _pendingParameterUpdate = null;
            await UpdateSelectedParameterAsync(parameter.Id, parameter.Value).ConfigureAwait(true);
        }
    }

    private async void ParameterTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ClearVstParameterViewModel parameter)
        {
            await UpdateSelectedParameterAsync(parameter.Id, parameter.Value).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Updates one Clear parameter in the chunk, writes it to OBS, reloads the filter, and verifies the accepted value.
    /// </summary>
    /// <param name="parameterId">The Clear XML parameter id.</param>
    /// <param name="value">The requested value.</param>
    private async Task UpdateSelectedParameterAsync(string parameterId, double value)
    {
        if (_selectedFilter is null)
        {
            return;
        }

        try
        {
            bool was_enabled = _selectedFilter.Enabled;
            
            // We're quantizing the parameters to one decimal place because the updates are more reliable that way.

            value = QuantizeParameterValue(parameterId, value);
            // We update our VST data chunk and then apply the chunk.
            string updated_chunk = _selectedFilter.Chunk.SetParameterValue(parameterId, value);
            await ApplyChunkAsync(updated_chunk, was_enabled).ConfigureAwait(true);

            await RefreshSelectedFilterSettingsAsync(parameterId, value).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = $"Update failed: {ex.Message}";
        }
    }

    /// <summary>
    /// Sends a rebuilt Clear VST chunk to OBS and reloads the live filter instance.
    /// </summary>
    /// <param name="chunkData">The base64 chunk to write.</param>
    /// <param name="wasEnabled">The filter enabled state to restore after reload.</param>
    private async Task ApplyChunkAsync(string chunkData, bool wasEnabled)
    {
        if (_selectedFilter is null)
        {
            return;
        }

        Dictionary<string, object?> update_settings = CreateFilterUpdateSettings(_selectedFilter, chunkData);
        await _obs.FiltersRequests.SetSourceFilterSettingsAsync(
            _selectedFilter.SourceName,
            _selectedFilter.FilterName,
            update_settings,
            true).ConfigureAwait(true);

        // Now we reload from the vst to make sure that we were able to set the settings properly.
        await ReloadFilterInstanceAsync(_selectedFilter.SourceName, _selectedFilter.FilterName, wasEnabled).ConfigureAwait(true);
    }

    /// <summary>
    /// Forces OBS/Clear to rehydrate the live VST instance from the updated chunk.
    /// </summary>
    /// <remarks>
    /// OBS can store the new filter settings without the open VST UI or DSP instance immediately applying them.
    /// Toggling the filter enabled state makes Clear reload the chunk.
    /// </remarks>
    /// <param name="sourceName">The OBS source name.</param>
    /// <param name="filterName">The OBS filter name.</param>
    /// <param name="wasEnabled">The original enabled state to restore.</param>
    private async Task ReloadFilterInstanceAsync(string sourceName, string filterName, bool wasEnabled)
    {
        try
        {
            await _obs.FiltersRequests.SetSourceFilterEnabledAsync(sourceName, filterName, !wasEnabled).ConfigureAwait(true);
            await Task.Delay(75).ConfigureAwait(true);
            await _obs.FiltersRequests.SetSourceFilterEnabledAsync(sourceName, filterName, wasEnabled).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = $"Updated settings, but could not reload filter instance: {ex.Message}";
        }
    }

    /// <summary>
    /// Builds the minimal OBS settings object needed to update a VST chunk.
    /// </summary>
    /// <param name="filter">The selected Clear filter.</param>
    /// <param name="updatedChunk">The rebuilt base64 chunk.</param>
    /// <returns>A minimal settings dictionary for <c>SetSourceFilterSettings</c>.</returns>
    private static Dictionary<string, object?> CreateFilterUpdateSettings(ClearVstFilterViewModel filter, string updatedChunk)
    {
        Dictionary<string, object?> settings = new(StringComparer.OrdinalIgnoreCase)
        {
            ["chunk_data"] = updatedChunk
        };
        if (!string.Equals(filter.Chunk.SettingsPropertyName, "chunk_data", StringComparison.OrdinalIgnoreCase))
        {
            settings[filter.Chunk.SettingsPropertyName] = updatedChunk;
        }

        JProperty? plugin_path = filter.Settings.Property("plugin_path", StringComparison.OrdinalIgnoreCase);
        if (plugin_path?.Value.Type == JTokenType.String)
        {
            settings[plugin_path.Name] = plugin_path.Value.Value<string>();
        }

        return settings;
    }

    /// <summary>
    /// Re-reads the selected filter from OBS after an update and synchronizes the visible controls.
    /// </summary>
    /// <param name="parameterId">The parameter that was changed.</param>
    /// <param name="value">The expected accepted value, or <see langword="null" /> to refresh without verification.</param>
    private async Task RefreshSelectedFilterSettingsAsync(string parameterId, double? value)
    {
        if (_selectedFilter is null)
        {
            return;
        }

        await Task.Delay(100).ConfigureAwait(true);
        var filter = await _obs.FiltersRequests.GetSourceFilterAsync(_selectedFilter.SourceName, _selectedFilter.FilterName).ConfigureAwait(true);
        JObject settings = filter.FilterSettings as JObject ?? JObject.FromObject(filter.FilterSettings);
        _selectedFilter.Settings = settings;
        _selectedFilter.Chunk = ClearVstChunk.Create(settings);
        SyncVisibleParameterValues();

        if (!value.HasValue)
        {
            return;
        }

        if (_selectedFilter.Chunk.GetParameterValue(parameterId) is double accepted_value)
        {
            if (Math.Abs(accepted_value - value.Value) < 0.001)
            {
                StatusTextBlock.Text = $"Updated {_selectedFilter.SourceName} / {_selectedFilter.FilterName}: {parameterId} = {accepted_value:0.###}";
                return;
            }

            StatusTextBlock.Text = $"OBS did not accept {_selectedFilter.SourceName} / {_selectedFilter.FilterName}: requested {parameterId} = {value.Value:0.###}, OBS still reports {accepted_value:0.###}.";
            return;
        }

        StatusTextBlock.Text = $"Sent {_selectedFilter.SourceName} / {_selectedFilter.FilterName}: {parameterId} = {value.Value:0.###}, but OBS did not return that parameter.";
    }

    /// <summary>
    /// Updates the already-created WPF controls from the latest chunk returned by OBS.
    /// </summary>
    private void SyncVisibleParameterValues()
    {
        if (_selectedFilter is null)
        {
            return;
        }

        _isLoadingSelection = true;
        try
        {
            foreach (ClearVstControlGroupViewModel group in _groups)
            {
                foreach (ClearVstParameterViewModel parameter in group.Toggles.Concat(group.Gains))
                {
                    if (_selectedFilter.Chunk.GetParameterValue(parameter.Id) is double value)
                    {
                        parameter.Value = value;
                    }
                }
            }

            if (_selectedFilter.Chunk.GetParameterValue("monoStereo") is double stereo)
            {
                StereoCheckBox.IsChecked = stereo >= 0.5;
            }
        }
        finally
        {
            _isLoadingSelection = false;
        }
    }

    /// <summary>
    /// Quantizes values to the precision Clear accepts reliably.
    /// </summary>
    /// <param name="parameterId">The Clear parameter id.</param>
    /// <param name="value">The requested value.</param>
    /// <returns>The value to write to the XML chunk.</returns>
    private static double QuantizeParameterValue(string parameterId, double value)
    {
        return parameterId.Contains("gain", StringComparison.OrdinalIgnoreCase)
            ? Math.Round(value, 1, MidpointRounding.AwayFromZero)
            : value;
    }

    /// <summary>
    /// Updates the main action buttons and optional status message while work is in progress.
    /// </summary>
    private void SetBusy(bool busy, string? message = null)
    {
        ConnectButton.IsEnabled = !busy;
        RefreshButton.IsEnabled = !busy && _isConnected;
        if (!string.IsNullOrWhiteSpace(message))
        {
            StatusTextBlock.Text = message;
        }
    }

    /// <summary>
    /// Converts common connection exceptions into demo-friendly troubleshooting messages.
    /// </summary>
    /// <param name="ex">The exception raised during connection.</param>
    /// <returns>A message suitable for the status bar.</returns>
    private static string GetConnectErrorMessage(Exception ex)
    {
        if (ex is TimeoutException)
        {
            return $"OBS did not respond within {CONNECT_TIMEOUT.TotalSeconds:0} seconds. Check the WebSocket port and that OBS WebSocket is enabled.";
        }

        string message = ex.InnerException?.Message ?? ex.Message;
        if (message.Contains("auth", StringComparison.OrdinalIgnoreCase) || message.Contains("password", StringComparison.OrdinalIgnoreCase))
        {
            return "OBS rejected the password. Check the WebSocket server password in OBS.";
        }

        if (message.Contains("actively refused", StringComparison.OrdinalIgnoreCase) || message.Contains("No connection", StringComparison.OrdinalIgnoreCase))
        {
            return "Could not connect to OBS. Check the host, port, and that OBS is running.";
        }

        return message;
    }

    /// <summary>
    /// Gets an existing Clear control group or creates it in stable display order.
    /// </summary>
    /// <param name="groupName">The Clear group name.</param>
    /// <returns>The group view model.</returns>
    private ClearVstControlGroupViewModel GetOrCreateGroup(string groupName)
    {
        ClearVstControlGroupViewModel? group = _groups.FirstOrDefault(item => string.Equals(item.Name, groupName, StringComparison.Ordinal));
        if (group is not null)
        {
            return group;
        }

        group = new ClearVstControlGroupViewModel(groupName);
        int insert_index = GetGroupInsertIndex(groupName);
        _groups.Insert(insert_index, group);
        return group;
    }

    /// <summary>
    /// Finds the insertion index that keeps groups ordered like the Clear plugin UI.
    /// </summary>
    /// <param name="groupName">The group name to insert.</param>
    /// <returns>The collection index where the group should be inserted.</returns>
    private int GetGroupInsertIndex(string groupName)
    {
        int order = ClearVstControlGroupViewModel.GetSortOrder(groupName);
        for (int index = 0; index < _groups.Count; index++)
        {
            if (ClearVstControlGroupViewModel.GetSortOrder(_groups[index].Name) > order)
            {
                return index;
            }
        }

        return _groups.Count;
    }
}
