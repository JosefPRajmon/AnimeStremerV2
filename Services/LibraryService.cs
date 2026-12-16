using AnimeStreamerV2.DbContextFile;
using AnimeStreamerV2.Models;
using Microsoft.EntityFrameworkCore;
using System.Text.RegularExpressions;

namespace AnimePlayerV2.Services
{
    public record LibraryFolder( string Name, int VideoCount, int ImportedCount );

    /// <summary>
    /// Imports an existing video library (one folder = one series). The files stay where they are and are never modified.
    /// </summary>
    public partial class LibraryService( AnimeDbContext context, MediaStorage storage )
    {
        private static readonly EnumerationOptions Recursive = new() { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 4 };
        private static readonly EnumerationOptions TopOnly = new() { IgnoreInaccessible = true };

        public async Task<List<LibraryFolder>> GetFoldersAsync()
        {
            if( storage.LibraryPath == null )
            {
                return [];
            }

            List<string> imported = await context.Episodes
                .Where( e => e.VideoPath != null && e.VideoPath.StartsWith( MediaStorage.LibraryPrefix ) )
                .Select( e => e.VideoPath! )
                .ToListAsync();

            return Directory.EnumerateDirectories( storage.LibraryPath, "*", TopOnly )
                .Select( d => Path.GetFileName( d ) )
                .Where( n => !IsSystemFolder( n ) )
                .Order( StringComparer.CurrentCultureIgnoreCase )
                .Select( n => new LibraryFolder( n, FindVideos( n ).Count, imported.Count( p => p.StartsWith( FolderPrefix( n ), StringComparison.Ordinal ) ) ) )
                .Where( f => f.VideoCount > 0 )
                .ToList();
        }

        /// <summary>Imports new videos from the folder and returns their number. Already imported files are skipped.</summary>
        public async Task<int> ImportAsync( string folder, string userId )
        {
            if( storage.LibraryPath == null || folder != MediaStorage.GetFileName( folder ) || IsSystemFolder( folder )
                || !Directory.Exists( Path.Combine( storage.LibraryPath, folder ) ) )
            {
                return 0;
            }

            string prefix = FolderPrefix( folder );
            List<AnimeEpisodeModel> existing = await context.Episodes
                .Where( e => e.VideoPath != null && e.VideoPath.StartsWith( prefix ) )
                .ToListAsync();
            HashSet<string> known = existing.Select( e => e.VideoPath! ).ToHashSet( StringComparer.Ordinal );
            List<string> newVideos = FindVideos( folder ).Where( v => !known.Contains( MediaStorage.LibraryPrefix + v ) ).ToList();
            if( newVideos.Count == 0 )
            {
                return 0;
            }

            await using var transaction = await context.Database.BeginTransactionAsync();
            AnimeModel? anime = existing.Count > 0 ? await context.Animes.FindAsync( existing[0].AnimeId ) : null;
            if( anime == null )
            {
                anime = new AnimeModel { Name = folder, Description = "Importováno z knihovny.", CountryOfOrigin = "Japan", CreaterId = userId };
                context.Animes.Add( anime );
                await context.SaveChangesAsync();
            }

            var lastEpisode = existing.GroupBy( e => e.Season ).ToDictionary( g => g.Key, g => g.Max( e => e.EpisodeNumber ) );
            foreach( string video in newVideos )
            {
                (int season, int? parsedNumber) = ParseEpisode( video );
                int number = parsedNumber ?? lastEpisode.GetValueOrDefault( season ) + 1;
                lastEpisode[season] = Math.Max( number, lastEpisode.GetValueOrDefault( season ) );

                context.Episodes.Add( new AnimeEpisodeModel
                {
                    AnimeId = anime.Id,
                    Name = Path.GetFileNameWithoutExtension( video ),
                    Season = season,
                    EpisodeNumber = number,
                    VideoPath = MediaStorage.LibraryPrefix + video,
                    Subtitles = FindSubtitles( video, userId )
                } );
            }
            await context.SaveChangesAsync();
            await transaction.CommitAsync();
            return newVideos.Count;
        }

        /// <summary>Reads the season and episode number from a relative path such as "Show/Season 2/[Group] Show - 05 [1080p].mkv".</summary>
        public static (int Season, int? Episode) ParseEpisode( string relativePath )
        {
            string[] segments = relativePath.Split( '/' );
            string name = Tags().Replace( Path.GetFileNameWithoutExtension( segments[^1] ), " " ).Replace( '_', ' ' );

            Match both = SeasonAndEpisode().Match( name );
            if( both.Success )
            {
                return (Math.Max( 1, int.Parse( both.Groups[1].Value ) ), int.Parse( both.Groups[2].Value ));
            }

            int season = FindSeason( name ) ?? segments[..^1].Reverse().Select( FindSeason ).FirstOrDefault( s => s != null ) ?? 1;
            string rest = Quality().Replace( Season().Replace( name, " " ), " " );
            Match episode = DashEpisode().Match( rest );
            if( !episode.Success )
            {
                episode = NamedEpisode().Match( rest );
            }
            if( !episode.Success )
            {
                episode = LastNumber().Match( rest );
            }
            return (season, episode.Success ? int.Parse( episode.Groups[1].Value ) : null);
        }

        private static int? FindSeason( string text )
        {
            Match match = Season().Match( text );
            return match.Success ? Math.Max( 1, int.Parse( match.Groups.Values.Skip( 1 ).First( g => g.Success ).Value ) ) : null;
        }

        private List<string> FindVideos( string folder ) =>
            Directory.EnumerateFiles( Path.Combine( storage.LibraryPath!, folder ), "*", Recursive )
                .Where( MediaStorage.IsVideo )
                .Select( f => Path.GetRelativePath( storage.LibraryPath!, f ).Replace( '\\', '/' ) )
                .Where( f => !f.Split( '/' ).Any( IsSystemFolder ) )
                .Order( StringComparer.OrdinalIgnoreCase )
                .ToList();

        private List<SubtitleModel> FindSubtitles( string video, string userId )
        {
            string fullPath = Path.Combine( storage.LibraryPath!, video );
            string baseName = Path.GetFileNameWithoutExtension( fullPath );
            return Directory.EnumerateFiles( Path.GetDirectoryName( fullPath )!, "*", TopOnly )
                .Where( MediaStorage.IsPlayableSubtitle )
                .Where( f => Path.GetFileNameWithoutExtension( f ) is var n && ( n.Equals( baseName, StringComparison.OrdinalIgnoreCase )
                    || n.StartsWith( baseName + ".", StringComparison.OrdinalIgnoreCase ) ) )
                .Select( f => new SubtitleModel
                {
                    Language = GetLanguage( Path.GetFileNameWithoutExtension( f )[baseName.Length..] ),
                    Path = MediaStorage.LibraryPrefix + Path.GetRelativePath( storage.LibraryPath!, f ).Replace( '\\', '/' ),
                    UplouderId = userId
                } )
                .ToList();
        }

        private static string GetLanguage( string suffix ) => suffix.TrimStart( '.' ).ToLowerInvariant() switch
        {
            "cs" or "cz" or "cze" or "ces" => "cs",
            "en" or "eng" => "envb",
            "ja" or "jp" or "jpn" => "ja",
            "" => "neznámý",
            string other => other
        };

        private static string FolderPrefix( string folder ) => $"{MediaStorage.LibraryPrefix}{folder}/";

        // #recycle, @eaDir and hidden folders on Synology
        private static bool IsSystemFolder( string name ) => name.StartsWith( '#' ) || name.StartsWith( '@' ) || name.StartsWith( '.' );

        [GeneratedRegex( @"\[[^\]]*\]|\([^)]*\)" )]
        private static partial Regex Tags();

        [GeneratedRegex( @"\bS(\d{1,2})[ ._-]*E(\d{1,4})", RegexOptions.IgnoreCase )]
        private static partial Regex SeasonAndEpisode();

        [GeneratedRegex( @"\b(?:S|season[ ._-]*|s[eé]rie[ ._-]*)(\d{1,2})\b|\b(\d{1,2})(?:st|nd|rd|th)[ ._-]+season\b|\b(\d{1,2})\.?[ _-]*(?:s[eé]rie|[rř]ada)\b", RegexOptions.IgnoreCase )]
        private static partial Regex Season();

        [GeneratedRegex( @"\b\d{3,4}[pi]\b|\b[xh]\.?26[45]\b|\b\d+-?bit\b", RegexOptions.IgnoreCase )]
        private static partial Regex Quality();

        [GeneratedRegex( @".*[ ._]-[ ._]*(\d{1,4})(?:v\d)?\b" )]
        private static partial Regex DashEpisode();

        [GeneratedRegex( @"\b(?:E|ep|episode|epizoda|d[ií]l)[ ._-]*(\d{1,4})\b", RegexOptions.IgnoreCase )]
        private static partial Regex NamedEpisode();

        [GeneratedRegex( @".*\b(\d{1,4})(?:v\d)?\b" )]
        private static partial Regex LastNumber();
    }
}
