using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;

namespace ObsClearVstDemo;

/// <summary>
/// Represents an OBS scene discovered during the scene scan.
/// </summary>
/// <param name="Name">The OBS scene name.</param>
/// <param name="IsCurrent">Whether this is the current program scene.</param>
internal sealed record SceneViewModel(string Name, bool IsCurrent)
{
    public override string ToString()
    {
        return IsCurrent ? $"{Name} (current)" : Name;
    }
}

/// <summary>
/// Represents a source filter that contains a Clear-compatible VST chunk.
/// </summary>
internal sealed class ClearVstFilterViewModel
{
    /// <summary>
    /// Creates a view model for one source/filter pair discovered through OBS WebSocket.
    /// </summary>
    public ClearVstFilterViewModel(string sourceName, string filterName, string kind, bool enabled, IReadOnlyList<string> scenes, JObject settings, ClearVstChunk chunk)
    {
        SourceName = sourceName;
        FilterName = filterName;
        Kind = kind;
        Enabled = enabled;
        Scenes = scenes;
        Settings = settings;
        Chunk = chunk;
    }

    /// <summary>
    /// Gets the OBS source name that owns the filter.
    /// </summary>
    public string SourceName { get; }

    /// <summary>
    /// Gets the OBS filter name.
    /// </summary>
    public string FilterName { get; }

    /// <summary>
    /// Gets the OBS filter kind, such as a VST filter kind.
    /// </summary>
    public string Kind { get; }

    /// <summary>
    /// Gets whether the filter was enabled when it was scanned.
    /// </summary>
    public bool Enabled { get; }

    /// <summary>
    /// Gets the scenes where this source was discovered.
    /// </summary>
    public IReadOnlyList<string> Scenes { get; }

    /// <summary>
    /// Gets or sets the latest OBS filter settings returned by OBS.
    /// </summary>
    public JObject Settings { get; set; }

    /// <summary>
    /// Gets or sets the parsed Clear chunk for the latest settings.
    /// </summary>
    public ClearVstChunk Chunk { get; set; }

    /// <summary>
    /// Gets a comma-separated scene list for display.
    /// </summary>
    public string SceneSummary => Scenes.Count == 0 ? "No scenes" : string.Join(", ", Scenes);
}

/// <summary>
/// Represents one Clear parameter as a WPF-bindable slider or toggle control.
/// </summary>
internal sealed class ClearVstParameterViewModel : INotifyPropertyChanged
{
    private double _value;
    private bool _isChecked;

    /// <summary>
    /// Creates a parameter view model and derives its display group, label, and control type.
    /// </summary>
    public ClearVstParameterViewModel(ClearVstParameter parameter)
    {
        Id = parameter.Id;
        DisplayName = ToDisplayName(parameter.Id);
        ShortLabel = ToShortLabel(parameter.Id);
        GroupName = ToGroupName(parameter.Id);
        IsToggle = IsToggleParameter(parameter.Id);
        _value = parameter.Value;
        _isChecked = parameter.Value >= 0.5;
        (Minimum, Maximum) = GetRange(parameter.Id, parameter.Value);
    }

    /// <summary>
    /// Raised when a bindable parameter property changes.
    /// </summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// Gets the Clear XML parameter id.
    /// </summary>
    public string Id { get; }

    /// <summary>
    /// Gets the friendly label shown in tooltips or gain rows.
    /// </summary>
    public string DisplayName { get; }

    /// <summary>
    /// Gets the compact label used for Clear-style toggles, such as S, M, or Invert.
    /// </summary>
    public string ShortLabel { get; }

    /// <summary>
    /// Gets the Clear control group this parameter belongs to.
    /// </summary>
    public string GroupName { get; }

    /// <summary>
    /// Gets whether this parameter should be shown as an on/off toggle.
    /// </summary>
    public bool IsToggle { get; }

    /// <summary>
    /// Gets the minimum slider value for gain parameters.
    /// </summary>
    public double Minimum { get; }

    /// <summary>
    /// Gets the maximum slider value for gain parameters.
    /// </summary>
    public double Maximum { get; }

    /// <summary>
    /// Gets or sets the numeric value written to the Clear XML.
    /// </summary>
    /// <remarks>
    /// Gain values are quantized to one decimal place because Clear's live VST instance is
    /// sensitive to arbitrary precision values that do not match the plugin UI.
    /// </remarks>
    public double Value
    {
        get => _value;
        set
        {
            value = IsToggle ? value : Math.Round(value, 1, MidpointRounding.AwayFromZero);
            if (Math.Abs(_value - value) < 0.0001)
            {
                return;
            }

            _value = value;
            _isChecked = value >= 0.5;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsChecked));
        }
    }

    /// <summary>
    /// Gets or sets a toggle value as a Boolean while keeping the XML value as 1.0 or 0.0.
    /// </summary>
    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value)
            {
                return;
            }

            _isChecked = value;
            _value = value ? 1.0 : 0.0;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Value));
        }
    }

    private static (double Minimum, double Maximum) GetRange(string id, double current)
    {
        return !IsToggleParameter(id) && id.Contains("gain", StringComparison.OrdinalIgnoreCase)
            ? (-30.0, 12.0)
            : (Math.Min(-1.0, Math.Floor(current - 1.0)), Math.Max(1.0, Math.Ceiling(current + 1.0)));
    }

    private static bool IsToggleParameter(string id)
    {
        return !id.Contains("gain", StringComparison.OrdinalIgnoreCase);
    }

    private static string ToGroupName(string id)
    {
        if (id.StartsWith("voiceReverb", StringComparison.Ordinal))
        {
            return "Voice Reverb";
        }

        if (string.Equals(id, "voiceWetGain", StringComparison.Ordinal))
        {
            return "Voice Reverb";
        }

        if (id.StartsWith("ambience", StringComparison.Ordinal))
        {
            return "Ambience";
        }

        if (id.StartsWith("voice", StringComparison.Ordinal))
        {
            return "Voice";
        }

        return "Utility";
    }

    private static string ToShortLabel(string id)
    {
        if (id.EndsWith("Solo", StringComparison.Ordinal))
        {
            return "S";
        }

        if (id.EndsWith("Mute", StringComparison.Ordinal))
        {
            return "M";
        }

        if (id.EndsWith("Diff", StringComparison.Ordinal))
        {
            return "Invert";
        }

        return ToDisplayName(id);
    }

    private static string ToDisplayName(string id)
    {
        return id switch
        {
            "ambienceDiff" => "Ambience Invert",
            "ambienceGain" => "Ambience Gain",
            "ambienceMute" => "Ambience Mute",
            "ambienceSolo" => "Ambience Solo",
            "ecoMode" => "Eco Mode",
            "mimiMode" => "Mimi Mode",
            "voiceDiff" => "Voice Invert",
            "voiceDryGain" => "Voice Dry Gain",
            "voiceMute" => "Voice Mute",
            "voiceReverbDiff" => "Voice Reverb Invert",
            "voiceReverbMute" => "Voice Reverb Mute",
            "voiceReverbSolo" => "Voice Reverb Solo",
            "voiceSolo" => "Voice Solo",
            "voiceWetGain" => "Voice Wet Gain",
            _ => SplitCamelCase(id).Replace(" Diff", " Invert", StringComparison.Ordinal)
        };
    }

    private static string SplitCamelCase(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        List<char> output = [];
        for (int index = 0; index < text.Length; index++)
        {
            char current = text[index];
            if (index > 0 && char.IsUpper(current) && !char.IsWhiteSpace(text[index - 1]))
            {
                output.Add(' ');
            }

            output.Add(index == 0 ? char.ToUpperInvariant(current) : current);
        }

        return new string(output.ToArray());
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

/// <summary>
/// Groups Clear parameters into the same major areas used by the plugin UI.
/// </summary>
internal sealed class ClearVstControlGroupViewModel
{
    /// <summary>
    /// Creates a group for related Clear parameters.
    /// </summary>
    /// <param name="name">The display group name.</param>
    public ClearVstControlGroupViewModel(string name)
    {
        Name = name;
    }

    /// <summary>
    /// Gets the display name of the Clear control group.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the Solo, Mute, Invert, and utility toggle parameters in display order.
    /// </summary>
    public ObservableCollection<ClearVstParameterViewModel> Toggles { get; } = [];

    /// <summary>
    /// Gets gain parameters in this group.
    /// </summary>
    public ObservableCollection<ClearVstParameterViewModel> Gains { get; } = [];

    /// <summary>
    /// Adds a parameter to the appropriate toggle or gain collection.
    /// </summary>
    /// <param name="parameter">The Clear parameter view model.</param>
    public void Add(ClearVstParameterViewModel parameter)
    {
        if (parameter.IsToggle)
        {
            InsertToggle(parameter);
        }
        else
        {
            Gains.Add(parameter);
        }
    }

    /// <summary>
    /// Gets the display order for a group name.
    /// </summary>
    /// <param name="name">The group name.</param>
    /// <returns>A stable sort key.</returns>
    public static int GetSortOrder(string name)
    {
        return name switch
        {
            "Ambience" => 0,
            "Voice" => 1,
            "Voice Reverb" => 2,
            _ => 3
        };
    }

    private void InsertToggle(ClearVstParameterViewModel parameter)
    {
        int order = GetToggleSortOrder(parameter.ShortLabel);
        for (int index = 0; index < Toggles.Count; index++)
        {
            if (GetToggleSortOrder(Toggles[index].ShortLabel) > order)
            {
                Toggles.Insert(index, parameter);
                return;
            }
        }

        Toggles.Add(parameter);
    }

    private static int GetToggleSortOrder(string label)
    {
        return label switch
        {
            "S" => 0,
            "M" => 1,
            "Invert" => 2,
            _ => 3
        };
    }
}
