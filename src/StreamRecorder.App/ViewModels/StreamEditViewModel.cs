using System.IO;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using StreamRecorder.App.Services;
using StreamRecorder.Core;

namespace StreamRecorder.App.ViewModels;

/// <summary>State of the Add / Edit stream dialog. The link is checked with the engine's own rules on every key press.</summary>
public sealed partial class StreamEditViewModel : ObservableObject
{
    private readonly IRecorderEngine _engine;
    private readonly PictureStore _pictures;
    private Channel? _existing;
    /// <summary>The name before the edit (null for a new stream): a rename moves its picture along.</summary>
    private readonly string? _originalName;
    private PictureChange _pictureChange;
    private byte[]? _chosenBytes;
    private ImageSource? _chosenImage;

    public StreamEditViewModel(IRecorderEngine engine, PictureStore pictures, Channel? existing)
    {
        _engine = engine;
        _pictures = pictures;
        _existing = existing;
        _originalName = existing?.Name;
        if (existing is null)
        {
            _autoRecord = engine.Settings.AutoRecordNewChannels;
        }
        else
        {
            _name = existing.Name;
            _url = existing.Url;
            _recorderIndex = (int)existing.Recorder;
            _autoRecord = existing.AutoRecord;
            _shortModeIndex = existing.RemoveShortOverride switch { null => 0, true => 1, false => 2 };
            _ownShortMinutes = existing.ShortMinutesOverride.HasValue;
        }
        _shortMinutes = existing?.ShortMinutesOverride ?? engine.Settings.ShortRecordingMinutes;
        Validate();
    }

    public bool IsNew => _existing is null;
    public string Title => IsNew ? "Add stream" : "Edit stream";
    public string SaveText => IsNew ? "Add stream" : "Save";

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _url = "";
    /// <summary>Matches <see cref="RecorderChoice"/>: Auto, FFmpeg, Streamlink.</summary>
    [ObservableProperty] private int _recorderIndex;
    [ObservableProperty] private bool _autoRecord;
    /// <summary>Remove short recordings of this stream: 0 = like the global setting, 1 = on, 2 = off.</summary>
    [ObservableProperty] private int _shortModeIndex;
    /// <summary>This stream has its own limit in minutes (otherwise the global one counts).</summary>
    [ObservableProperty] private bool _ownShortMinutes;
    [ObservableProperty] private double _shortMinutes;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanSave))] private bool _linkValid;
    [ObservableProperty] private string _typeLine = "";
    [ObservableProperty] private string _linkError = "";
    [ObservableProperty] private string _serverError = "";

    public bool CanSave => LinkValid;

    private bool? ShortOverride => ShortModeIndex switch { 1 => true, 2 => false, _ => null };
    private int? ShortMinutesOverride => OwnShortMinutes ? (int)ShortMinutes : null;

    partial void OnNameChanged(string value)
    {
        ServerError = "";
        // the preview follows the typed name until the user chose or removed a picture here
        OnPropertyChanged(nameof(Initials));
        if (_pictureChange == PictureChange.None) NotifyPicture();
    }

    // ---- picture (nothing is written before Save) ----

    [ObservableProperty] private string _pictureError = "";

    public string Initials => StreamRowViewModel.MakeInitials(Name);

    /// <summary>What the preview shows: the chosen picture, nothing after Remove, otherwise the picture of the typed name.</summary>
    public ImageSource? PreviewImage => _pictureChange switch
    {
        PictureChange.Chosen => _chosenImage,
        PictureChange.Removed => null,
        _ => _pictures.Load(Name),
    };

    public bool HasPicture => PreviewImage is not null;

    public string SharedHint => _engine.Settings.FolderPerChannel
        ? "Streams with the same name share this picture and the same folder."
        : "Streams with the same name share this picture.";

    private void NotifyPicture()
    {
        OnPropertyChanged(nameof(PreviewImage));
        OnPropertyChanged(nameof(HasPicture));
    }

    /// <summary>Reads and checks a picture file now (so a bad file is reported here and never after the stream was saved).</summary>
    public async Task ChoosePictureAsync(string path)
    {
        PictureError = "";
        try
        {
            var bytes = await Task.Run(() => PictureStore.Prepare(path));
            _chosenImage = PictureStore.Decode(bytes) ?? throw new PictureException("This file is not a picture the app can read.");
            _chosenBytes = bytes;
            _pictureChange = PictureChange.Chosen;
            NotifyPicture();
        }
        catch (PictureException ex)
        {
            PictureError = ex.Message;
        }
    }

    public void RemovePicture()
    {
        PictureError = "";
        _chosenBytes = null;
        _chosenImage = null;
        _pictureChange = PictureChange.Removed;
        NotifyPicture();
    }

    partial void OnUrlChanged(string value) => Validate();

    partial void OnRecorderIndexChanged(int value) => Validate();

    private void Validate()
    {
        ServerError = "";
        var url = Url.Trim();
        if (url.Length == 0)
        {
            LinkValid = false;
            TypeLine = "";
            LinkError = "";
            return;
        }
        var info = _engine.DescribeLink(url, (RecorderChoice)RecorderIndex);
        LinkValid = info.IsValid;
        TypeLine = info.IsValid ? $"{info.Label}, recorded with {info.RecorderName}" : "";
        LinkError = info.IsValid ? "" : info.Error ?? "This link is not valid.";
    }

    /// <summary>
    /// Adds or updates the channel, then applies the picture under the final name. A refusal by the engine is shown in the dialog
    /// and false is returned, with no picture changed. When only the picture fails the stream is already saved: the dialog stays open
    /// and a retry updates that stream (it is never added twice).
    /// </summary>
    public bool Save()
    {
        Channel saved;
        try
        {
            var recorder = (RecorderChoice)RecorderIndex;
            if (_existing is null)
            {
                saved = _engine.AddChannel(Name.Trim(), Url.Trim(), AutoRecord, recorder);
                if (ShortOverride != null || ShortMinutesOverride != null)
                {
                    _engine.UpdateChannel(saved with { RemoveShortOverride = ShortOverride, ShortMinutesOverride = ShortMinutesOverride });
                    saved = _engine.Channels.FirstOrDefault(c => c.Id == saved.Id) ?? saved;
                }
            }
            else
            {
                _engine.UpdateChannel(_existing with { Name = Name.Trim(), Url = Url.Trim(), Recorder = recorder, AutoRecord = AutoRecord, RemoveShortOverride = ShortOverride, ShortMinutesOverride = ShortMinutesOverride });
                // an empty name is derived from the link by the engine: take the stored one
                saved = _engine.Channels.FirstOrDefault(c => c.Id == _existing.Id) ?? _existing with { Name = Name.Trim() };
            }
        }
        catch (UserInputException ex)
        {
            ServerError = ex.Message;
            return false;
        }

        try
        {
            if (_pictureChange != PictureChange.None || _originalName is not null)
                _pictures.ApplyChange(_originalName, saved.Name, _pictureChange, _chosenBytes,
                    _engine.Channels.Where(c => c.Id != saved.Id).Select(c => c.Name));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _existing = saved;   // the stream exists now: a retry updates it
            ServerError = $"The stream was saved, but its picture could not be saved ({ex.Message}). Press Save to try again, or Cancel to keep the stream without it.";
            return false;
        }
    }
}
