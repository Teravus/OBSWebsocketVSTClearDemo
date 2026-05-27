# OBS Clear VST Control Demo

This is a small WPF demonstration app for controlling the Supertone Clear VST2 filter in OBS through OBS WebSocket.

![Video of the application modifying settings](https://raw.githubusercontent.com/Teravus/OBSWebsocketVSTClearDemo/main/OBSWebsocketVSTClearDemo/asset/Clear_Automation_demo.gif)

The purpose is not to be a polished audio tool. It is a reference implementation that shows how to:

- Connect to OBS WebSocket.
- Enumerate scenes and scene sources.
- Query each source's filters.
- Identify VST filters that contain Clear's saved parameter chunk.
- Decode Clear's base64 VST chunk.
- Find and edit Clear's XML parameters.
- Send the updated chunk back to OBS.
- Force OBS/Clear to reload the updated VST state.

## Running The Demo

1. In OBS, enable the WebSocket server.
2. Add a VST 2.x filter using Supertone Clear to one or more audio sources.
3. Run `ObsClearVstDemo`.
4. Enter the OBS WebSocket URL, for example:

   ```text
   ws://127.0.0.1:4455
   ```

5. Enter the OBS WebSocket password.
6. Click `Connect`.
7. Select a source/filter from `Sources With Clear VST Chunk`.
8. Change a gain slider or toggle.

The demo writes the changed value back to OBS, toggles the filter off/on to force the VST instance to reload, then re-reads the filter settings to verify the value OBS accepted.

## OBS WebSocket Flow

The demo uses the `OBSWebSocket5` NuGet package. The important calls are:

1. Connect:

   ```csharp
   await obs.ConnectAsync(new Uri(url), auth);
   ```

2. List scenes:

   ```csharp
   var scene_response = await obs.ScenesRequests.GetSceneListAsync();
   ```

3. List scene items for each scene:

   ```csharp
   var items_response = await obs.SceneItemsRequests.GetSceneItemListAsync(sceneName);
   ```

4. Query filters for each source:

   ```csharp
   var filters_response = await obs.FiltersRequests.GetSourceFilterListAsync(sourceName);
   ```

5. Read one filter after selecting/updating:

   ```csharp
   var filter = await obs.FiltersRequests.GetSourceFilterAsync(sourceName, filterName);
   ```

6. Write updated filter settings:

   ```csharp
   await obs.FiltersRequests.SetSourceFilterSettingsAsync(
       sourceName,
       filterName,
       settings,
       true);
   ```

7. Force the live VST instance to reload:

   ```csharp
   await obs.FiltersRequests.SetSourceFilterEnabledAsync(sourceName, filterName, false);
   await Task.Delay(75);
   await obs.FiltersRequests.SetSourceFilterEnabledAsync(sourceName, filterName, true);
   ```

If the filter was originally disabled, preserve and restore that disabled state instead of always restoring `true`.

## Scanning Scenes For Sources

OBS stores filters on sources, not scenes. A source may appear in multiple scenes.

The demo scans like this:

1. Get all scenes.
2. For each scene, call `GetSceneItemListAsync(sceneName)`.
3. Read each scene item's `sourceName`.
4. Build a unique source list.
5. For each unique source, call `GetSourceFilterListAsync(sourceName)`.
6. Keep filters that look like a VST filter and contain Clear-style chunk data.

The scan is intentionally tolerant. Some OBS source types cannot be queried for filters, so failures for individual sources are ignored.

## Finding Clear VST Filters

Clear appears as a VST filter in OBS. The demo treats a filter as a candidate if:

- The filter kind contains `vst`, or
- The settings contain `plugin_path`, or
- The settings contain `chunk_data`, or
- The settings contain `data_chunk`.

Then it attempts to parse the chunk. A filter is treated as Clear-like only if the decoded base64 contains a `GoyoParameter` XML payload and expected parameter names such as `monoStereo`.

## Clear Chunk Format

OBS stores VST2 plugin state as a base64 string in the filter settings. For Clear, the decoded bytes contain an XML payload embedded in a larger binary chunk.

Observed XML shape:

```xml
<?xml version="1.0" encoding="UTF-8"?>
<GoyoParameter>
  <PARAM id="ambienceGain" value="-5.9" />
  <PARAM id="voiceDryGain" value="2.3" />
  <PARAM id="voiceWetGain" value="0.1" />
  <PARAM id="monoStereo" value="1.0" />
</GoyoParameter>
```

The demo:

1. Base64-decodes `chunk_data`.
2. Finds the byte range from `<?xml` through `</GoyoParameter>`.
3. Parses that range as XML.
4. Updates one `<PARAM>` value.
5. Re-serializes only the XML payload.
6. Preserves the original binary prefix and suffix.
7. Base64-encodes the full chunk again.

This matters because the chunk is not just XML. Replacing it with only XML would break the VST state.

## Writing Back To OBS

The most reliable update shape found so far is a minimal filter settings dictionary:

```csharp
var settings = new Dictionary<string, object?>
{
    ["chunk_data"] = updatedChunk,
    ["plugin_path"] = pluginPath
};
```

Some OBS/plugin paths may expose `data_chunk`; the demo can read either `chunk_data` or `data_chunk`. For writes, `chunk_data` is the important property. The demo also includes the discovered alias if needed.

After writing, the demo toggles the filter enabled state. Without that reload step, OBS may store the new chunk while the live Clear plugin UI and DSP keep using the old in-memory state.

## Clear Parameters

The demo groups parameters to mirror Clear's UI:

- `Ambience`
  - `ambienceGain`
  - `ambienceSolo`
  - `ambienceMute`
  - `ambienceDiff` shown as `Invert`

- `Voice`
  - `voiceDryGain`
  - `voiceSolo`
  - `voiceMute`
  - `voiceDiff` shown as `Invert`

- `Voice Reverb`
  - `voiceWetGain`
  - `voiceReverbSolo`
  - `voiceReverbMute`
  - `voiceReverbDiff` shown as `Invert`

- `Utility`
  - `ecoMode`
  - `mimiMode`

The `S` toggle means solo. The `M` toggle means mute. Toggle values are sent as `1.0` for on and `0.0` for off.

## Important Quirks

Clear is sensitive to gain value precision. Arbitrary decimal values can make the plugin behave as if it is stuck. Quantizing gain values to one decimal place made updates apply reliably:

```csharp
value = Math.Round(value, 1, MidpointRounding.AwayFromZero);
```

This matches Clear's visible UI, which displays values like `-5.9 dB`, `2.3 dB`, and `0.1 dB`.

The plugin also may not immediately refresh after `SetSourceFilterSettingsAsync`. Toggling the OBS filter enabled state is required for the live plugin instance to pick up the new chunk.

## Files To Study

- `MainWindow.xaml.cs`
  - OBS WebSocket connection.
  - Scene/source/filter scanning.
  - Filter setting updates.
  - Filter reload and verification.

- `ClearVstChunk.cs`
  - Base64 decode.
  - XML extraction.
  - Parameter read/update.
  - Rebuilding the base64 chunk.

- `ViewModels.cs`
  - Parameter grouping.
  - Toggle/gain display logic.
  - Gain quantization.

## Safety Notes

This demo edits OBS filter settings directly. Before experimenting:

- Save or duplicate your OBS scene collection.
- Test on a copy of a source/filter first.
- Avoid sending arbitrary XML or arbitrary binary data as `chunk_data`.
- Preserve the plugin path and the original binary prefix/suffix.

