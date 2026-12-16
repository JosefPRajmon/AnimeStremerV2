using AnimeStreamerV2.DbContextFile;
using AnimeStreamerV2.Models;
using Microsoft.EntityFrameworkCore;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;

namespace AnimePlayerV2.Services
{
    public record MediaJobStatus( string State, int Percent = 0, string? Message = null );

    /// <summary>
    /// Processes videos one at a time in the background using ffmpeg: extracts embedded subtitles with their fonts
    /// and, on request, converts the video to a browser-friendly MP4. Source files are only read.
    /// </summary>
    public class MediaProcessor( IServiceScopeFactory scopes, MediaStorage storage, IConfiguration configuration, ILogger<MediaProcessor> logger ) : BackgroundService
    {
        private record Job( int EpisodeId, bool Convert );

        private static readonly HashSet<string> TextSubtitles = new() { "ass", "ssa", "subrip", "srt", "webvtt", "mov_text", "text" };

        private readonly Channel<Job> _queue = Channel.CreateUnbounded<Job>();
        // Převod si vyžádal člověk, nesmí čekat na titulky celé knihovny
        private readonly Channel<Job> _conversionQueue = Channel.CreateUnbounded<Job>();
        // Právě puštěný díl předběhne zbytek knihovny
        private readonly Channel<Job> _urgentQueue = Channel.CreateUnbounded<Job>();
        private readonly ConcurrentDictionary<int, bool> _urgent = new();
        // Čtení velkých souborů po jednom, jinak disk NASu nestíhá obsluhovat stránky a přehrávání
        private readonly SemaphoreSlim _disk = new( 1, 1 );
        private readonly ConcurrentDictionary<int, MediaJobStatus> _conversions = new();
        private readonly ConcurrentDictionary<int, int> _subtitlePercent = new();
        private readonly object _backgroundLock = new();
        private (int EpisodeId, CancellationTokenSource Run)? _background;
        private volatile bool _working;

        /// <summary>Number of videos waiting for processing, including the current one.</summary>
        public int Remaining => _queue.Reader.Count + ( _working ? 1 : 0 );

        public void QueueSubtitles( int episodeId ) => _queue.Writer.TryWrite( new Job( episodeId, false ) );

        /// <summary>Returns true while the subtitles of the episode are still being extracted and moves it to the front.</summary>
        public bool PrepareSubtitles( int episodeId )
        {
            if( File.Exists( storage.GetProcessedMarkerPath( episodeId ) ) )
            {
                return false;
            }
            // Hodnota false znamená, že pokus už skončil chybou
            if( _urgent.TryAdd( episodeId, true ) )
            {
                _urgentQueue.Writer.TryWrite( new Job( episodeId, false ) );
                InterruptBackground( episodeId );
            }
            return _urgent.GetValueOrDefault( episodeId );
        }

        /// <summary>Progress of the subtitle extraction, 0 while it waits.</summary>
        public int GetSubtitlePercent( int episodeId ) => _subtitlePercent.GetValueOrDefault( episodeId );

        // Čtení velkého souboru na pozadí trvá i minuty, člověk u přehrávače na něj nesmí čekat
        private void InterruptBackground( int episodeId )
        {
            lock( _backgroundLock )
            {
                if( _background is { } current && current.EpisodeId != episodeId )
                {
                    current.Run.Cancel();
                }
            }
        }

        private async Task WaitForUrgentAsync( CancellationToken token )
        {
            while( _urgent.Values.Any( waiting => waiting ) )
            {
                await Task.Delay( 500, token );
            }
        }

        /// <summary>Queues a conversion unless one is already waiting or running.</summary>
        public void QueueConversion( int episodeId )
        {
            var waiting = new MediaJobStatus( "waiting" );
            MediaJobStatus current = _conversions.AddOrUpdate( episodeId, waiting, ( _, old ) => old.State is "waiting" or "running" ? old : waiting );
            if( ReferenceEquals( current, waiting ) )
            {
                _conversionQueue.Writer.TryWrite( new Job( episodeId, true ) );
            }
        }

        public MediaJobStatus GetStatus( int episodeId ) =>
            _conversions.TryGetValue( episodeId, out MediaJobStatus? status ) ? status
                : File.Exists( storage.GetConvertedPath( episodeId ) ) ? new MediaJobStatus( "done", 100 )
                : new MediaJobStatus( "none" );

        protected override async Task ExecuteAsync( CancellationToken stoppingToken )
        {
            await QueueUnfinishedAsync( stoppingToken );
            await Task.WhenAll( RunQueueAsync( _queue, stoppingToken ), RunQueueAsync( _conversionQueue, stoppingToken ), RunQueueAsync( _urgentQueue, stoppingToken ) );
        }

        private async Task RunQueueAsync( Channel<Job> queue, CancellationToken stoppingToken )
        {
            await foreach( Job job in queue.Reader.ReadAllAsync( stoppingToken ) )
            {
                bool background = queue == _queue;
                using var run = CancellationTokenSource.CreateLinkedTokenSource( stoppingToken );
                if( !job.Convert )
                {
                    _working = true;
                }
                try
                {
                    if( background )
                    {
                        lock( _backgroundLock )
                        {
                            _background = (job.EpisodeId, run);
                        }
                        await WaitForUrgentAsync( run.Token );
                    }
                    await ProcessAsync( job, run.Token );
                }
                catch( OperationCanceledException ) when( stoppingToken.IsCancellationRequested )
                {
                    return;
                }
                catch( OperationCanceledException ) when( run.IsCancellationRequested )
                {
                    // Přednost dostal puštěný díl, tenhle se zpracuje později
                    QueueSubtitles( job.EpisodeId );
                }
                catch( Exception ex )
                {
                    logger.LogError( ex, "Processing of episode {EpisodeId} failed.", job.EpisodeId );
                    if( job.Convert )
                    {
                        string message = ex is Win32Exception ? "Na serveru chybí ffmpeg." : "Převod se nepovedl, podrobnosti jsou v logu.";
                        _conversions[job.EpisodeId] = new MediaJobStatus( "failed", 0, message );
                    }
                }
                finally
                {
                    if( background )
                    {
                        lock( _backgroundLock )
                        {
                            _background = null;
                        }
                    }
                }
                if( !job.Convert )
                {
                    _working = false;
                    _subtitlePercent.TryRemove( job.EpisodeId, out _ );
                    if( !background )
                    {
                        _urgent.TryUpdate( job.EpisodeId, false, true );
                    }
                }
            }
        }

        /// <summary>The queue is kept in memory, so after a restart it is rebuilt from episodes without a marker.</summary>
        private async Task QueueUnfinishedAsync( CancellationToken token )
        {
            try
            {
                await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                var context = scope.ServiceProvider.GetRequiredService<AnimeDbContext>();
                List<int> ids = await context.Episodes.Where( e => e.VideoPath != null ).Select( e => e.Id ).ToListAsync( token );
                ids.Where( id => !File.Exists( storage.GetProcessedMarkerPath( id ) ) ).ToList().ForEach( QueueSubtitles );
            }
            catch( Exception ex ) when( !token.IsCancellationRequested )
            {
                logger.LogWarning( ex, "Unfinished episodes could not be loaded." );
            }
        }

        /// <summary>Saves a frame from the first third of the video. Returns false when no frame was produced.</summary>
        public async Task<bool> CreateThumbnailAsync( string source, string target, CancellationToken token )
        {
            await WaitForUrgentAsync( token );
            await _disk.WaitAsync( token );
            try
            {
                return await SaveFrameAsync( source, target, token );
            }
            finally
            {
                _disk.Release();
            }
        }

        private async Task<bool> SaveFrameAsync( string source, string target, CancellationToken token )
        {
            string output = await RunAsync( "ffprobe", ["-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", source], null, token );
            double duration = double.TryParse( output.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds ) ? seconds : 0;
            Directory.CreateDirectory( Path.GetDirectoryName( target )! );
            await RunAsync( "ffmpeg", ["-v", "error", "-nostdin", "-y", "-ss", ( duration * 0.3 ).ToString( "0.###", CultureInfo.InvariantCulture ), "-i", source,
                "-map", "0:V:0", "-frames:v", "1", "-vf", "scale=480:-2", "-q:v", "4", target], null, token );
            return File.Exists( target );
        }

        private async Task ProcessAsync( Job job, CancellationToken token )
        {
            bool locked = true;
            await _disk.WaitAsync( token );
            try
            {
                await ProcessAsync( job, () =>
                {
                    _disk.Release();
                    locked = false;
                }, token );
            }
            finally
            {
                if( locked )
                {
                    _disk.Release();
                }
            }
        }

        private async Task ProcessAsync( Job job, Action releaseDisk, CancellationToken token )
        {
            await using AsyncServiceScope scope = scopes.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<AnimeDbContext>();
            AnimeEpisodeModel? episode = await context.Episodes.Include( e => e.Subtitles ).FirstOrDefaultAsync( e => e.Id == job.EpisodeId, token );
            string? source = episode?.VideoPath == null ? null : storage.GetVideoPath( episode.Id, episode.VideoPath, episode.VideoType );
            if( episode == null || !File.Exists( source ) )
            {
                if( job.Convert )
                {
                    _conversions[job.EpisodeId] = new MediaJobStatus( "failed", 0, "Soubor s videem nebyl nalezen." );
                }
                return;
            }

            if( !job.Convert && File.Exists( storage.GetProcessedMarkerPath( job.EpisodeId ) ) )
            {
                return;
            }

            if( job.Convert )
            {
                _conversions[job.EpisodeId] = new MediaJobStatus( "running" );
            }

            using JsonDocument info = JsonDocument.Parse( await RunAsync( "ffprobe",
                ["-v", "error", "-show_streams", "-show_format", "-of", "json", source], null, token ) );
            List<JsonElement> streams = info.RootElement.TryGetProperty( "streams", out JsonElement list ) ? list.EnumerateArray().ToList() : [];

            try
            {
                await ExtractSubtitlesAsync( context, episode, source, streams, Duration( info.RootElement ), token );
                string marker = storage.GetProcessedMarkerPath( episode.Id );
                Directory.CreateDirectory( Path.GetDirectoryName( marker )! );
                await File.WriteAllTextAsync( marker, "", token );
            }
            catch( Exception ex ) when( job.Convert && ex is not OperationCanceledException )
            {
                // Vadné titulky nesmí zabránit převodu videa
                logger.LogWarning( ex, "Subtitles of episode {EpisodeId} could not be extracted.", episode.Id );
            }

            if( job.Convert )
            {
                releaseDisk();
                await ConvertAsync( episode.Id, source, streams, info.RootElement, token );
                _conversions[job.EpisodeId] = new MediaJobStatus( "done", 100 );
            }
        }

        private async Task ExtractSubtitlesAsync( AnimeDbContext context, AnimeEpisodeModel episode, string source, List<JsonElement> streams, double duration, CancellationToken token )
        {
            List<JsonElement> missing = streams
                .Where( s => Text( s, "codec_type" ) == "subtitle" && TextSubtitles.Contains( Text( s, "codec_name" ) ) )
                .Where( s => !episode.Subtitles.Any( e => e.Path == SubtitleName( s ) ) )
                .ToList();
            if( missing.Count == 0 )
            {
                return;
            }

            string directory = Path.Combine( storage.RootPath, episode.Id.ToString(), "subtitle" );
            string fonts = storage.GetFontsPath( episode.Id );
            Directory.CreateDirectory( directory );
            Directory.CreateDirectory( fonts );

            // Vše jedním průchodem, soubor se z disku čte jen jednou. Názvy příloh se záměrně nepřebírají z videa.
            var arguments = new List<string> { "-v", "error", "-nostdin", "-y", "-progress", "pipe:1" };
            foreach( JsonElement font in streams.Where( IsFont ) )
            {
                int index = Index( font );
                arguments.AddRange( [$"-dump_attachment:{index}", Path.Combine( fonts, $"{index}{FontExtension( font )}" )] );
            }
            arguments.AddRange( ["-i", source] );
            foreach( JsonElement subtitle in missing )
            {
                string codec = Text( subtitle, "codec_name" ) is "ass" or "ssa" ? "copy" : "ass";
                arguments.AddRange( ["-map", $"0:{Index( subtitle )}", "-c:s", codec, "-f", "ass", Path.Combine( directory, SubtitleName( subtitle ) )] );
            }
            await RunAsync( "ffmpeg", arguments, line =>
            {
                if( Percent( line, duration ) is int percent )
                {
                    _subtitlePercent[episode.Id] = percent;
                }
            }, token );

            foreach( JsonElement subtitle in missing )
            {
                bool tagged = subtitle.TryGetProperty( "tags", out JsonElement tags );
                string language = tagged ? Text( tags, "language" ) : "";
                string title = tagged ? Text( tags, "title" ) : "";
                episode.Subtitles.Add( new SubtitleModel { Language = MediaStorage.NormalizeLanguage( language ), Path = SubtitleName( subtitle ), Version = title == "" ? "1.0" : title } );
            }
            await context.SaveChangesAsync( token );
        }

        private async Task ConvertAsync( int episodeId, string source, List<JsonElement> streams, JsonElement info, CancellationToken token )
        {
            JsonElement video = streams.FirstOrDefault( s => Text( s, "codec_type" ) == "video" && !IsCover( s ) );
            if( video.ValueKind == JsonValueKind.Undefined )
            {
                throw new InvalidOperationException( "The file has no video stream." );
            }
            JsonElement audio = streams.FirstOrDefault( s => Text( s, "codec_type" ) == "audio" );

            // 10bitové H.264, časté u anime, prohlížeče nepřehrají, proto nestačí kontrolovat jen kodek
            bool copyVideo = Text( video, "codec_name" ) == "h264" && Text( video, "pix_fmt" ) is ("yuv420p" or "yuvj420p");
            string target = storage.GetConvertedPath( episodeId );
            string temporary = Path.Combine( storage.TempPath, $"convert_{episodeId}.mp4" );
            Directory.CreateDirectory( Path.GetDirectoryName( target )! );

            var arguments = new List<string> { "-v", "error", "-nostdin", "-y", "-progress", "pipe:1", "-i", source, "-map", $"0:{Index( video )}" };
            arguments.AddRange( copyVideo
                ? ["-c:v", "copy"]
                : ["-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p", "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2"] );
            if( audio.ValueKind != JsonValueKind.Undefined )
            {
                arguments.AddRange( ["-map", $"0:{Index( audio )}"] );
                arguments.AddRange( Text( audio, "codec_name" ) == "aac" ? ["-c:a", "copy"] : ["-c:a", "aac", "-b:a", "192k", "-ac", "2"] );
            }
            arguments.AddRange( ["-map_metadata", "-1", "-map_chapters", "-1", "-movflags", "+faststart", temporary] );

            double duration = Duration( info );
            try
            {
                await RunAsync( "ffmpeg", arguments, line =>
                {
                    if( Percent( line, duration ) is int percent )
                    {
                        _conversions[episodeId] = new MediaJobStatus( "running", percent );
                    }
                }, token );
                File.Move( temporary, target, true );
            }
            finally
            {
                File.Delete( temporary );
            }
        }

        private async Task<string> RunAsync( string tool, IEnumerable<string> arguments, Action<string>? onLine, CancellationToken token )
        {
            string? folder = configuration["Ffmpeg:Folder"];
            var start = new ProcessStartInfo( string.IsNullOrWhiteSpace( folder ) ? tool : Path.Combine( folder, tool ) )
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach( string argument in arguments )
            {
                start.ArgumentList.Add( argument );
            }

            using Process process = Process.Start( start )!;
            try
            {
                LowerPriority( process );
                Task<string> errors = process.StandardError.ReadToEndAsync( token );
                var output = new System.Text.StringBuilder();
                while( await process.StandardOutput.ReadLineAsync( token ) is string line )
                {
                    if( onLine == null )
                    {
                        output.AppendLine( line );
                    }
                    else
                    {
                        onLine( line );
                    }
                }
                await process.WaitForExitAsync( token );
                if( process.ExitCode != 0 )
                {
                    throw new InvalidOperationException( $"{tool} failed ({process.ExitCode}): {await errors}" );
                }
                return output.ToString();
            }
            catch
            {
                if( !process.HasExited )
                {
                    process.Kill( true );
                }
                throw;
            }
        }

        // Stránky a přehrávání mají přednost před zpracováním na pozadí
        private static void LowerPriority( Process process )
        {
            try
            {
                process.PriorityClass = ProcessPriorityClass.BelowNormal;
            }
            catch( Exception ex ) when( ex is InvalidOperationException or Win32Exception )
            {
                // Krátký příkaz mohl mezitím skončit
            }
        }

        private static double Duration( JsonElement info ) => info.TryGetProperty( "format", out JsonElement format )
            && double.TryParse( Text( format, "duration" ), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds ) ? seconds : 0;

        // Řádek z výstupu ffmpeg -progress
        private static int? Percent( string line, double duration ) =>
            duration > 0 && line.StartsWith( "out_time_us=" ) && long.TryParse( line["out_time_us=".Length..], out long position )
                ? (int)Math.Clamp( position / 10_000 / duration, 0, 99 ) : null;

        private static string SubtitleName( JsonElement stream ) => $"embedded_{Index( stream )}.ass";

        private static int Index( JsonElement stream ) => stream.GetProperty( "index" ).GetInt32();

        private static string Text( JsonElement element, string name ) =>
            element.TryGetProperty( name, out JsonElement value ) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

        private static bool IsCover( JsonElement stream ) =>
            stream.TryGetProperty( "disposition", out JsonElement disposition )
            && disposition.TryGetProperty( "attached_pic", out JsonElement cover ) && cover.GetInt32() == 1;

        private static bool IsFont( JsonElement stream ) => Text( stream, "codec_type" ) == "attachment" && FontExtension( stream ) != "";

        private static string FontExtension( JsonElement stream )
        {
            string codec = Text( stream, "codec_name" );
            string name = stream.TryGetProperty( "tags", out JsonElement tags ) ? Path.GetExtension( Text( tags, "filename" ) ).ToLowerInvariant() : "";
            return name is ".ttf" or ".otf" or ".ttc" ? name : codec switch { "ttf" => ".ttf", "otf" => ".otf", _ => "" };
        }
    }
}
