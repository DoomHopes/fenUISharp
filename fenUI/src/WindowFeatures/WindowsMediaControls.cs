using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using FenUISharp;
using FenUISharp.Logging;
using SkiaSharp;
using Windows.Foundation;
using Windows.Media;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace FenUISharp.WinFeatures
{
    public struct PlaybackInfo
    {
        public bool? isShuffling;
        public GlobalSystemMediaTransportControlsSessionPlaybackStatus? playbackState;
        public MediaPlaybackAutoRepeatMode? repeatMode;
        public MediaPlaybackType? mediaType;

        public string title;
        public string album;
        public string artist;
        public string albumArtist;

        public string? sourceAppModelId;

        public double duration;
        public double position;

        public SKImage? thumbnail;

        public PlaybackInfo() : this(false) { }

        public PlaybackInfo(bool init)
        {
            isShuffling = false;
            playbackState = GlobalSystemMediaTransportControlsSessionPlaybackStatus.Stopped;
            repeatMode = MediaPlaybackAutoRepeatMode.None;
            mediaType = MediaPlaybackType.Unknown;
            title = "";
            album = "";
            artist = "";
            albumArtist = "";
            sourceAppModelId = null;
            duration = 0;
            position = 0;
            thumbnail = null;
        }
    }

    public class WindowsMediaControls
    {
        static GlobalSystemMediaTransportControlsSessionManager? globSessionManager;
        static GlobalSystemMediaTransportControlsSession? currentSession;

        static PlaybackInfo cachedInfo = new PlaybackInfo();
        public static PlaybackInfo CachedInfo => cachedInfo;

        public static Action? onMediaUpdated { get; set; }
        public static Action? onThumbnailUpdated { get; set; }
        public static Action? onTimelineUpdated { get; set; }
        public static Action? onSessionChanged { get; set; }

        public static bool IsMediaActive()
        {
            if (globSessionManager?.GetCurrentSession() == null)
                return false;

            var playbackInfo = currentSession?.GetPlaybackInfo();
            if (playbackInfo == null)
                return false;

            // return playbackInfo.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Opened;
            return true;
        }

        static bool continousPolling = true;
        public static bool ContinousPolling
        {
            get => continousPolling;
            set
            {
                if (globSessionManager != null && continousPolling != value)
                {
                    if (value)
                        globSessionManager.SessionsChanged -= SessionChangedHandler;
                    else
                        globSessionManager.SessionsChanged += SessionChangedHandler;
                }
                continousPolling = value;
            }
        }

        public WindowsMediaControls()
        {
            InitWindowsMediaControls();
            PollMediaInfoThread();
        }

        static void PollMediaInfoThread()
        {
            var thread = new Thread(() =>
            {
                while (true)
                {
                    if (ContinousPolling)
                    {
                        currentSession = globSessionManager?.GetCurrentSession();
                        if (currentSession != null)
                        {
                            try
                            {
                                UpdateInfo().Wait();
                            }
                            catch (Exception e) { continue; }
                        }
                        Thread.Sleep(500);
                    }
                    else
                    {
                        Thread.Sleep(1000);
                    }
                }
            });
            thread.Name = "Media Transport Controls Poller";
            thread.IsBackground = true;
            thread.Start();
        }

        private static async void InitWindowsMediaControls()
        {
            try
            {
                CreateSessionManager();

                TrySubscribeToCurrentSession();
                await UpdateInfo();
            }
            catch (Exception e)
            {
                FLogger.Error("Exception in InitWindowsMediaControls: " + e.Message);
            }
        }

        private static async void CreateSessionManager()
        {
            try
            {
                var requestOperation = GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                if (requestOperation == null) return;

                var manager = await requestOperation;
                if (manager == null) return;

                globSessionManager = manager;

                if (!ContinousPolling)
                {
                    globSessionManager.SessionsChanged += SessionChangedHandler;
                }

                globSessionManager.SessionsChanged += (x, y) => onSessionChanged?.Invoke();
            }
            catch (Exception e)
            {
                FLogger.Error("Exception in CreateSessionManager: " + e.Message);
            }
        }

        private static void SessionChangedHandler(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args)
        {
            TrySubscribeToCurrentSession();
        }

        public static async Task UpdateInfo()
        {
            if (globSessionManager == null) CreateSessionManager();
            if (currentSession == null) currentSession = globSessionManager?.GetCurrentSession();

            // Фиксируем локальную ссылку на сессию, чтобы избежать гонок между потоками
            var session = currentSession;
            if (session != null)
            {
                try
                {
                    var mediaPropertiesOperation = session.TryGetMediaPropertiesAsync();
                    if (mediaPropertiesOperation == null) return;

                    var info = await mediaPropertiesOperation;
                    if (info == null) return;

                    var playbackInfo = session.GetPlaybackInfo();
                    // if (playbackInfo == null) return;

                    var timelineProperties = session.GetTimelineProperties();

                    bool infoChanged = info.Title != cachedInfo.title || info.Artist != cachedInfo.artist;

                    cachedInfo.title = info.Title;
                    cachedInfo.artist = info.Artist;
                    cachedInfo.album = info.AlbumTitle;
                    cachedInfo.albumArtist = info.AlbumArtist;
                    cachedInfo.sourceAppModelId = session.SourceAppUserModelId;

                    if (playbackInfo != null)
                    {
                        cachedInfo.isShuffling = playbackInfo.IsShuffleActive;
                        cachedInfo.repeatMode = playbackInfo.AutoRepeatMode;
                        cachedInfo.playbackState = playbackInfo.PlaybackStatus;
                        cachedInfo.mediaType = playbackInfo.PlaybackType;
                    }

                    if (timelineProperties != null)
                    {
                        TimeSpan duration = timelineProperties.EndTime - timelineProperties.StartTime;
                        bool isUpdatedTimeline = cachedInfo.duration != duration.TotalSeconds ||
                                                 cachedInfo.position != timelineProperties.Position.TotalSeconds;
                        cachedInfo.duration = duration.TotalSeconds;
                        cachedInfo.position = timelineProperties.Position.TotalSeconds;

                        if (isUpdatedTimeline && ContinousPolling)
                            onTimelineUpdated?.Invoke();
                    }

                    if (infoChanged && ContinousPolling)
                    {
                        try
                        {
                            // Multiple checks required for apps that take their time to update the cover art. TODO: Add a real solution like actual continous polling
                            UpdateThumbnailAsync();
                            Thread.Sleep(1000);
                            UpdateThumbnailAsync();
                            Thread.Sleep(1000);
                            UpdateThumbnailAsync();
                        }
                        catch (Exception) { return; }
                    }
                }
                catch (Exception e)
                {
                    FLogger.Error("Exception in WindowsMediaControls: " + e.Message);
                }
            }
            else
            {
                cachedInfo = new PlaybackInfo();
            }
        }

        private static SKImage? lastThumbnail;

        private static async void UpdateThumbnailAsync()
        {
            // Фиксируем локальную ссылку на сессию, чтобы не упасть при её обнулении в другом потоке
            var session = currentSession;
            if (session == null) return;

            try
            {
                var mediaPropertiesOperation = session.TryGetMediaPropertiesAsync();
                if (mediaPropertiesOperation == null) return;

                var info = await mediaPropertiesOperation;
                if (info == null) return;

                var thumbnail = info.Thumbnail;
                if (thumbnail != null)
                {
                    var openReadOperation = thumbnail.OpenReadAsync();
                    if (openReadOperation == null)
                    {
                        cachedInfo.thumbnail = null;
                        return;
                    }

                    using var stream = await openReadOperation;
                    if (stream == null)
                    {
                        cachedInfo.thumbnail = null;
                        return;
                    }

                    cachedInfo.thumbnail = ConvertThumbnailToSkImage(stream);

                    if (lastThumbnail == null || !AreThumbnailsEqual(lastThumbnail, cachedInfo.thumbnail))
                    {
                        onThumbnailUpdated?.Invoke();
                        onMediaUpdated?.Invoke();
                        lastThumbnail = cachedInfo.thumbnail;
                    }
                }
                else
                {
                    cachedInfo.thumbnail = null;
                }
            }
            catch (COMException)
            {
                return;
            }
            catch (Exception e)
            {
                FLogger.Error("Exception in UpdateThumbnailAsync: " + e.Message);
            }
        }

        private const int THUMBNAIL_SIZE = 512;

        private static SKImage? ConvertThumbnailToSkImage(IRandomAccessStreamWithContentType thumbnailStream)
        {
            using var skStream = new SKManagedStream(thumbnailStream.AsStream());
            var originalBitmap = SKBitmap.Decode(skStream);
            if (originalBitmap == null) return null;

            var resizedBitmap = originalBitmap.Resize(new SKImageInfo(THUMBNAIL_SIZE, THUMBNAIL_SIZE), SKFilterQuality.High);
            originalBitmap.Dispose();

            return resizedBitmap != null ? SKImage.FromBitmap(resizedBitmap) : null;
        }

        private static bool AreThumbnailsEqual(SKImage? img1, SKImage? img2)
        {
            if (img1 == null && img2 == null) return true;
            if (img1 == null || img2 == null) return false;
            if (img1.Width != img2.Width || img1.Height != img2.Height) return false;

            // Quick pixel comparison at a few points
            using var bitmap1 = SKBitmap.FromImage(img1);
            using var bitmap2 = SKBitmap.FromImage(img2);

            // Sample a few pixels instead of comparing entire image
            var samplePoints = new[] { (0, 0), (img1.Width / 2, img1.Height / 2), (img1.Width - 1, img1.Height - 1) };

            foreach (var (x, y) in samplePoints)
            {
                if (bitmap1.GetPixel(x, y) != bitmap2.GetPixel(x, y))
                    return false;
            }

            return true;
        }

        static void TrySubscribeToCurrentSession()
        {
            var newSession = globSessionManager?.GetCurrentSession();

            if (newSession == currentSession) return;

            if (currentSession != null)
            {
                currentSession.MediaPropertiesChanged -= MediaPropertiesChangedHandler;
                currentSession.PlaybackInfoChanged -= PlaybackInfoChangedHandler;
            }

            currentSession = newSession;

            if (currentSession != null)
            {
                currentSession.MediaPropertiesChanged += MediaPropertiesChangedHandler;
                currentSession.PlaybackInfoChanged += PlaybackInfoChangedHandler;
            }
        }

        public static async void SetTimelineTime(TimeSpan time)
        {
            var session = currentSession;
            if (session == null) return;

            try
            {
                var changePositionOperation = session.TryChangePlaybackPositionAsync(time.Ticks);
                if (changePositionOperation == null) return;

                await changePositionOperation;
            }
            catch (Exception e)
            {
                FLogger.Error("Exception in SetTimelineTime: " + e.Message);
            }
        }

        private static async void MediaPropertiesChangedHandler(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
        {
            try
            {
                await UpdateInfo();
                onMediaUpdated?.Invoke();
            }
            catch (Exception e)
            {
                FLogger.Error("Exception in MediaPropertiesChangedHandler: " + e.Message);
            }
        }

        private static async void PlaybackInfoChangedHandler(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
        {
            try
            {
                await UpdateInfo();
                onTimelineUpdated?.Invoke();
            }
            catch (Exception e)
            {
                FLogger.Error("Exception in PlaybackInfoChangedHandler: " + e.Message);
            }
        }

        private static async Task AwaitOperationIfNotNullAsync(IAsyncOperation<bool>? operation)
        {
            if (operation == null) return;
            await operation;
        }

        public static void TriggerMediaControl(MediaControlTrigger trigger)
        {
            Task.Run(async () =>
            {
                var session = currentSession;
                if (session == null) return;

                try
                {
                    var playbackInfo = session.GetPlaybackInfo();
                    switch (trigger)
                    {
                        case MediaControlTrigger.Play:
                            await AwaitOperationIfNotNullAsync(session.TryPlayAsync());
                            break;
                        case MediaControlTrigger.Stop:
                            await AwaitOperationIfNotNullAsync(session.TryStopAsync());
                            break;
                        case MediaControlTrigger.PlayPauseToggle:
                            await AwaitOperationIfNotNullAsync(session.TryTogglePlayPauseAsync());
                            break;
                        case MediaControlTrigger.SkipNext:
                            await AwaitOperationIfNotNullAsync(session.TrySkipNextAsync());
                            break;
                        case MediaControlTrigger.SkipPrevious:
                            await AwaitOperationIfNotNullAsync(session.TrySkipPreviousAsync());
                            break;
                        case MediaControlTrigger.ToggleShuffle:
                            if (playbackInfo != null)
                                await AwaitOperationIfNotNullAsync(session.TryChangeShuffleActiveAsync(!playbackInfo.IsShuffleActive.GetValueOrDefault()));
                            break;
                        case MediaControlTrigger.SwapLoopMode:
                            if (playbackInfo != null)
                            {
                                MediaPlaybackAutoRepeatMode nextMode = playbackInfo.AutoRepeatMode switch
                                {
                                    MediaPlaybackAutoRepeatMode.None => MediaPlaybackAutoRepeatMode.Track,
                                    MediaPlaybackAutoRepeatMode.Track => MediaPlaybackAutoRepeatMode.List,
                                    _ => MediaPlaybackAutoRepeatMode.None
                                };
                                await AwaitOperationIfNotNullAsync(session.TryChangeAutoRepeatModeAsync(nextMode));
                            }
                            break;
                    }

                    await UpdateInfo();
                }
                catch (Exception e)
                {
                    FLogger.Error("Exception in TriggerMediaControl: " + e.Message);
                }
            });
        }
    }

    public enum MediaControlTrigger
    {
        Play, PlayPauseToggle, Stop,
        SkipNext, SkipPrevious,
        ToggleShuffle, SwapLoopMode
    }
}
