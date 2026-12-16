using AnimeStreamerV2.DbContextFile;
using AnimeStreamerV2.Models;
using Microsoft.EntityFrameworkCore;
using System.ComponentModel;
using System.Net;
using System.Text.Json;

namespace AnimePlayerV2.Services
{
    /// <summary>
    /// Fills in missing pictures in the background: series covers from the library folder or AniList,
    /// episode thumbnails from the video itself. Pictures chosen by the user are never replaced.
    /// </summary>
    public class ArtworkService( IServiceScopeFactory scopes, MediaStorage storage, MediaProcessor processor,
        IConfiguration configuration, ILogger<ArtworkService> logger ) : BackgroundService
    {
        private const long MaxCoverSize = 10 * 1024 * 1024;
        private const string Query = "query($search:String){Page(perPage:1){media(search:$search,type:ANIME,format_not_in:[MUSIC],sort:SEARCH_MATCH){title{romaji}coverImage{extraLarge}}}}";

        // AniList povoluje řádově desítky dotazů za minutu
        private static readonly TimeSpan RequestDelay = TimeSpan.FromSeconds( 2.5 );
        private static readonly TimeSpan RetryAfter = TimeSpan.FromHours( 24 );

        private readonly SemaphoreSlim _wake = new( 0, 1 );
        private readonly Dictionary<string, DateTime> _failed = [];

        private volatile bool _working;
        private int _covers;
        private int _thumbnails;

        public bool Working => _working || _wake.CurrentCount > 0;
        public int RemainingCovers => _covers;
        public int RemainingThumbnails => _thumbnails;

        /// <summary>Starts the next round without waiting for the timer.</summary>
        public void Wake()
        {
            try
            {
                _wake.Release();
            }
            catch( SemaphoreFullException )
            {
                // Další průchod už je naplánovaný
            }
        }

        protected override async Task ExecuteAsync( CancellationToken stoppingToken )
        {
            await Task.Yield();
            while( !stoppingToken.IsCancellationRequested )
            {
                _working = true;
                await RunStepAsync( AddCoversAsync, stoppingToken );
                _covers = 0;
                await RunStepAsync( AddThumbnailsAsync, stoppingToken );
                _thumbnails = 0;
                _working = false;
                await _wake.WaitAsync( TimeSpan.FromHours( 1 ), stoppingToken );
            }
        }

        private async Task RunStepAsync( Func<CancellationToken, Task> step, CancellationToken token )
        {
            try
            {
                await step( token );
            }
            catch( Exception ex ) when( !token.IsCancellationRequested )
            {
                logger.LogWarning( ex, "Pictures could not be completed, the next attempt is in an hour." );
            }
        }

        private async Task AddCoversAsync( CancellationToken token )
        {
            await using AsyncServiceScope scope = scopes.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<AnimeDbContext>();
            var missing = await context.Animes
                .Where( a => a.IconPath == null )
                .Select( a => new { a.Id, a.Name, Video = context.Episodes.Where( e => e.AnimeId == a.Id && e.VideoPath != null && e.VideoPath.StartsWith( MediaStorage.LibraryPrefix ) ).OrderBy( e => e.Season ).ThenBy( e => e.EpisodeNumber ).Select( e => e.VideoPath ).FirstOrDefault() } )
                .ToListAsync( token );

            bool download = configuration.GetValue( "Library:DownloadCovers", true );
            using var client = new HttpClient( new HttpClientHandler { AllowAutoRedirect = false } ) { Timeout = TimeSpan.FromSeconds( 30 ), MaxResponseContentBufferSize = MaxCoverSize };
            var waiting = missing.Where( a => a.Video != null && CanTry( $"anime{a.Id}" ) ).ToList();
            for( int i = 0; i < waiting.Count; i++ )
            {
                var anime = waiting[i];
                _covers = waiting.Count - i;
                (byte[] Content, string Extension)? cover = await FindLocalCoverAsync( anime.Id, anime.Video!, token );
                if( cover == null && download )
                {
                    string[] names = [anime.Name, LibraryService.GetTitle( anime.Video! )];
                    foreach( string name in names.Where( n => n.Length > 1 ).Distinct( StringComparer.OrdinalIgnoreCase ) )
                    {
                        cover = await DownloadCoverAsync( client, name, token );
                        await Task.Delay( RequestDelay, token );
                        if( cover != null )
                        {
                            break;
                        }
                    }
                }
                if( cover == null )
                {
                    _failed[$"anime{anime.Id}"] = DateTime.UtcNow;
                    continue;
                }

                string fileName = $"cover{cover.Value.Extension}";
                string directory = Path.Combine( storage.RootPath, anime.Id.ToString() );
                Directory.CreateDirectory( directory );
                await File.WriteAllBytesAsync( Path.Combine( directory, fileName ), cover.Value.Content, token );
                await context.Animes.Where( a => a.Id == anime.Id && a.IconPath == null )
                    .ExecuteUpdateAsync( s => s.SetProperty( a => a.IconPath, $"anime/{anime.Id}/{fileName}" ), token );
            }
        }

        /// <summary>Looks for poster.jpg, cover.jpg or folder.jpg next to the video and in the folder above it.</summary>
        private async Task<(byte[], string)?> FindLocalCoverAsync( int id, string video, CancellationToken token )
        {
            string? directory = Path.GetDirectoryName( storage.GetVideoPath( id, video, null ) );
            for( int level = 0; level < 2 && directory != null && storage.LibraryPath != null && directory.Length > storage.LibraryPath.Length && Directory.Exists( directory ); level++ )
            {
                string? file = Directory.EnumerateFiles( directory )
                    .Where( f => Path.GetFileNameWithoutExtension( f ).ToLowerInvariant() is "poster" or "cover" or "folder" )
                    .FirstOrDefault( f => MediaStorage.IsImage( f ) && new FileInfo( f ).Length <= MaxCoverSize );
                if( file != null )
                {
                    return (await File.ReadAllBytesAsync( file, token ), Path.GetExtension( file ).ToLowerInvariant());
                }
                directory = Path.GetDirectoryName( directory );
            }
            return null;
        }

        private async Task<(byte[], string)?> DownloadCoverAsync( HttpClient client, string name, CancellationToken token )
        {
            using HttpResponseMessage response = await client.PostAsJsonAsync( "https://graphql.anilist.co",
                new { query = Query, variables = new { search = name } }, token );
            if( response.StatusCode == HttpStatusCode.NotFound )
            {
                return null;
            }
            response.EnsureSuccessStatusCode();

            using JsonDocument result = JsonDocument.Parse( await response.Content.ReadAsStringAsync( token ) );
            JsonElement media = result.RootElement.GetProperty( "data" ).GetProperty( "Page" ).GetProperty( "media" );
            if( media.GetArrayLength() == 0
                || !Uri.TryCreate( media[0].GetProperty( "coverImage" ).GetProperty( "extraLarge" ).GetString(), UriKind.Absolute, out Uri? address )
                || address.Scheme != Uri.UriSchemeHttps || !address.Host.EndsWith( ".anilist.co", StringComparison.OrdinalIgnoreCase ) )
            {
                return null;
            }

            using HttpResponseMessage image = await client.GetAsync( address, token );
            image.EnsureSuccessStatusCode();
            string extension = image.Content.Headers.ContentType?.MediaType switch { "image/jpeg" => ".jpg", "image/png" => ".png", "image/webp" => ".webp", _ => "" };
            logger.LogInformation( "Cover for {Name}: {Title}", name, media[0].GetProperty( "title" ).GetProperty( "romaji" ).GetString() );
            return extension == "" ? null : (await image.Content.ReadAsByteArrayAsync( token ), extension);
        }

        private async Task AddThumbnailsAsync( CancellationToken token )
        {
            await using AsyncServiceScope scope = scopes.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<AnimeDbContext>();
            List<AnimeEpisodeModel> episodes = await context.Episodes.AsNoTracking()
                .Where( e => e.EpisodeIcon == null && e.VideoPath != null )
                .OrderBy( e => e.AnimeId ).ThenBy( e => e.Season ).ThenBy( e => e.EpisodeNumber )
                .ToListAsync( token );
            episodes.RemoveAll( e => !CanTry( $"episode{e.Id}" ) );
            for( int i = 0; i < episodes.Count; i++ )
            {
                // Obaly nově přidaných sérií mají přednost před náhledy dílů
                if( _wake.CurrentCount > 0 )
                {
                    return;
                }
                AnimeEpisodeModel episode = episodes[i];
                _thumbnails = episodes.Count - i;
                string source = storage.GetVideoPath( episode.Id, episode.VideoPath!, episode.VideoType );
                try
                {
                    if( !File.Exists( source ) || !await processor.CreateThumbnailAsync( source, storage.GetThumbnailPath( episode.Id ), token ) )
                    {
                        _failed[$"episode{episode.Id}"] = DateTime.UtcNow;
                        continue;
                    }
                }
                catch( Exception ex ) when( ex is not Win32Exception && !token.IsCancellationRequested )
                {
                    logger.LogWarning( "Thumbnail of episode {EpisodeId} failed: {Message}", episode.Id, ex.Message );
                    _failed[$"episode{episode.Id}"] = DateTime.UtcNow;
                    continue;
                }
                await context.Episodes.Where( e => e.Id == episode.Id && e.EpisodeIcon == null )
                    .ExecuteUpdateAsync( s => s.SetProperty( e => e.EpisodeIcon, $"anime/{episode.Id}/{MediaStorage.ThumbnailName}" ), token );
            }
        }

        private bool CanTry( string key ) => !_failed.TryGetValue( key, out DateTime last ) || DateTime.UtcNow - last > RetryAfter;
    }
}
