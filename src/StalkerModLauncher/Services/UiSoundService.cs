using System.Reflection;
using NAudio.Vorbis;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using StalkerModLauncher.Resources;

namespace StalkerModLauncher.Services;

public enum UiSoundEffect
{
    ButtonPress,
    ProfileActionsOpened,
    ProfileActionsClosed
}

public sealed class UiSoundService : IDisposable
{
    private const float Volume = 0.45f;
    private const string ResourcePrefix = "StalkerModLauncher.Resources.Sounds.";
    private static readonly TimeSpan DefaultInitializationRetryCooldown = TimeSpan.FromSeconds(30);
    private readonly object _sync = new();
    private readonly Dictionary<UiSoundEffect, CachedSound> _sounds = new();
    private readonly TimeProvider _timeProvider;
    private readonly Func<IWavePlayer> _playerFactory;
    private readonly TimeSpan _retryCooldown;
    private MixingSampleProvider? _mixer;
    private IWavePlayer? _output;
    private DateTimeOffset? _lastInitializationFailureUtc;
    private bool _isDisposed;
    private bool _isInitialized;

    public UiSoundService()
        : this(TimeProvider.System, CreateDefaultPlayer, DefaultInitializationRetryCooldown)
    {
    }

    internal UiSoundService(
        TimeProvider? timeProvider,
        Func<IWavePlayer>? playerFactory,
        TimeSpan? retryCooldown = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _playerFactory = playerFactory ?? CreateDefaultPlayer;
        _retryCooldown = retryCooldown ?? DefaultInitializationRetryCooldown;
    }

    internal int InitializationAttemptCount { get; private set; }
    internal int SoundDecodeCount { get; private set; }

    /// <summary>
    /// Opens the output device and decodes the short interface effects once.
    /// Keeping this pipeline alive prevents a first click from being lost while
    /// Windows initializes a newly created audio device.
    /// </summary>
    public void Initialize()
    {
        if (_isDisposed || _isInitialized)
        {
            return;
        }

        IWavePlayer? failedOutput = null;
        lock (_sync)
        {
            if (_isDisposed || _isInitialized)
            {
                return;
            }

            if (_lastInitializationFailureUtc is { } lastFailure &&
                _timeProvider.GetUtcNow() - lastFailure < _retryCooldown)
            {
                return;
            }

            InitializationAttemptCount++;
            try
            {
                var buttonPress = GetOrLoadSound(UiSoundEffect.ButtonPress);
                var opened = GetOrLoadSound(UiSoundEffect.ProfileActionsOpened);
                var closed = GetOrLoadSound(UiSoundEffect.ProfileActionsClosed);

                if (!buttonPress.WaveFormat.Equals(opened.WaveFormat) ||
                    !buttonPress.WaveFormat.Equals(closed.WaveFormat))
                {
                    throw new InvalidOperationException(Strings.Error_SoundFormatMismatch);
                }

                _mixer = new MixingSampleProvider(buttonPress.WaveFormat)
                {
                    ReadFully = true
                };
                _output = _playerFactory();
                _output.Init(_mixer);
                _output.Play();
                _lastInitializationFailureUtc = null;
                _isInitialized = true;
            }
            catch
            {
                // Interface sounds are optional and must never interrupt the launcher.
                _lastInitializationFailureUtc = _timeProvider.GetUtcNow();
                _isInitialized = false;
                _mixer = null;
                failedOutput = _output;
                _output = null;
            }
        }

        DisposeOutputQuietly(failedOutput);
    }

    public void Play(UiSoundEffect effect)
    {
        Initialize();

        IWavePlayer? failedOutput = null;
        lock (_sync)
        {
            if (_isDisposed || !_isInitialized || _mixer is null ||
                !_sounds.TryGetValue(effect, out var sound))
            {
                return;
            }

            try
            {
                // A new provider starts at the beginning, so several rapid clicks
                // can overlap without reopening the audio device.
                _mixer.AddMixerInput(new CachedSoundSampleProvider(sound));
            }
            catch
            {
                // Keep the UI responsive if the current output device disappears.
                _lastInitializationFailureUtc = _timeProvider.GetUtcNow();
                _isInitialized = false;
                _mixer = null;
                failedOutput = _output;
                _output = null;
            }
        }

        DisposeOutputQuietly(failedOutput);
    }

    public void Dispose()
    {
        IWavePlayer? output;
        lock (_sync)
        {
            if (_isDisposed)
            {
                return;
            }

            _isDisposed = true;
            _isInitialized = false;
            _mixer = null;
            _sounds.Clear();
            output = _output;
            _output = null;
        }

        try
        {
            output?.Stop();
            output?.Dispose();
        }
        catch
        {
            // The output device may already have been disconnected by Windows.
        }
    }

    private CachedSound GetOrLoadSound(UiSoundEffect effect)
    {
        if (_sounds.TryGetValue(effect, out var cached))
        {
            return cached;
        }

        var fileName = effect switch
        {
            UiSoundEffect.ButtonPress => "pda_btn_press.ogg",
            UiSoundEffect.ProfileActionsOpened => "pda_guide.ogg",
            UiSoundEffect.ProfileActionsClosed => "pda_guide_2.ogg",
            _ => throw new ArgumentOutOfRangeException(nameof(effect), effect, null)
        };

        using var source = typeof(UiSoundService).Assembly
            .GetManifestResourceStream(ResourcePrefix + fileName)
            ?? throw new InvalidOperationException(LocalizedText.Format(Strings.Error_SoundMissingFormat, fileName));
        using var reader = new VorbisWaveReader(source);
        var sampleProvider = reader.ToSampleProvider();
        var samples = new List<float>();
        var buffer = new float[reader.WaveFormat.SampleRate * reader.WaveFormat.Channels];

        int read;
        while ((read = sampleProvider.Read(buffer, 0, buffer.Length)) > 0)
        {
            for (var index = 0; index < read; index++)
            {
                samples.Add(buffer[index]);
            }
        }

        var sound = new CachedSound(sampleProvider.WaveFormat, samples.ToArray());
        _sounds[effect] = sound;
        SoundDecodeCount++;
        return sound;
    }

    private static IWavePlayer CreateDefaultPlayer() => new WaveOutEvent
    {
        // Three 80 ms buffers are stable even on busy or older audio
        // drivers. The output is already running, so this does not
        // reintroduce the missed first-click issue.
        DesiredLatency = 240,
        NumberOfBuffers = 3,
        Volume = Volume
    };

    private static void DisposeOutputQuietly(IWavePlayer? output)
    {
        if (output is null)
        {
            return;
        }

        try
        {
            output.Dispose();
        }
        catch
        {
            // No action is needed for an output that did not finish initialization.
        }
    }

    private sealed class CachedSound(WaveFormat waveFormat, float[] samples)
    {
        public WaveFormat WaveFormat { get; } = waveFormat;
        public float[] Samples { get; } = samples;
    }

    private sealed class CachedSoundSampleProvider(CachedSound sound) : ISampleProvider
    {
        private int _position;

        public WaveFormat WaveFormat => sound.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            var available = Math.Min(count, sound.Samples.Length - _position);
            if (available <= 0)
            {
                return 0;
            }

            Array.Copy(sound.Samples, _position, buffer, offset, available);
            _position += available;
            return available;
        }
    }
}
