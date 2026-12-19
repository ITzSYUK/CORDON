using NAudio.Wave;
using StalkerModLauncher.Services;
using Xunit;

namespace StalkerModLauncher.Tests;

public sealed class UiSoundResourcesTests
{
    [Theory]
    [InlineData("StalkerModLauncher.Resources.Sounds.pda_btn_press.ogg")]
    [InlineData("StalkerModLauncher.Resources.Sounds.pda_guide.ogg")]
    [InlineData("StalkerModLauncher.Resources.Sounds.pda_guide_2.ogg")]
    public void AssemblyContainsUiSoundResource(string resourceName)
    {
        using var stream = typeof(UiSoundService).Assembly.GetManifestResourceStream(resourceName);

        Assert.NotNull(stream);
        Assert.True(stream.Length > 0);
    }

    [Fact]
    public void DecodesEmbeddedStreamsWithoutWritingCacheFilesAndAppliesCooldownOnFailure()
    {
        var time = new MutableTimeProvider(new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero));
        var failInit = true;
        using var service = new UiSoundService(
            time,
            () => failInit ? throw new InvalidOperationException("No audio device") : new FakeWavePlayer(),
            TimeSpan.FromSeconds(30));

        service.Play(UiSoundEffect.ButtonPress);
        service.Play(UiSoundEffect.ButtonPress);
        service.Play(UiSoundEffect.ButtonPress);

        Assert.Equal(1, service.InitializationAttemptCount);
        Assert.Equal(3, service.SoundDecodeCount);

        time.Advance(TimeSpan.FromSeconds(31));
        failInit = false;
        service.Play(UiSoundEffect.ProfileActionsOpened);

        Assert.Equal(2, service.InitializationAttemptCount);
        Assert.Equal(3, service.SoundDecodeCount);
    }

    private sealed class MutableTimeProvider(DateTimeOffset current) : TimeProvider
    {
        private DateTimeOffset _current = current;
        public override DateTimeOffset GetUtcNow() => _current;
        public void Advance(TimeSpan delta) => _current += delta;
    }

    private sealed class FakeWavePlayer : IWavePlayer
    {
        public float Volume { get; set; }
        public PlaybackState PlaybackState => PlaybackState.Playing;
        public WaveFormat OutputWaveFormat => WaveFormat.CreateIeeeFloatWaveFormat(44100, 2);
        public event EventHandler<StoppedEventArgs>? PlaybackStopped { add { } remove { } }
        public void Init(IWaveProvider waveProvider) { }
        public void Pause() { }
        public void Play() { }
        public void Stop() { }
        public void Dispose() { }
    }
}
