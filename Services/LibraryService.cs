using AnimeStreamerV2.DbContextFile;
using AnimeStreamerV2.Models;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AnimePlayerV2.Services
{
    public record LibraryFolder( string Name, string Series, int VideoCount, int ImportedCount, bool Selected );

    /// <summary>The chosen anime folder. Every subfolder that is not excluded is imported, including the ones added later.</summary>
    public class LibrarySettings
    {
        public string Folder { get; set; } = "";
        public string UserId { get; set; } = "";
        public HashSet<string> Excluded { get; set; } = [];

        /// <summary>Files imported before. The automatic scan skips them, so deleted episodes do not come back.</summary>
        public HashSet<string> Processed { get; set; } = [];
    }

    /// <summary>
    /// Imports an existing video library (one folder = one series). The files stay where they are and are never modified.
    /// </summary>
    public partial class LibraryService( AnimeDbContext context, MediaStorage storage, MediaProcessor processor, ArtworkService artwork )
    {
        /// <summary>Represents videos placed directly in the chosen folder.</summary>
        public const string LooseFiles = ".";

        private static readonly EnumerationOptions Recursive = new() { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 4 };
        private static readonly EnumerationOptions TopOnly = new() { IgnoreInaccessible = true };
        private static readonly string[] UnsortedFolders = ["download", "downloads", "roztřídit", "roztridit", "podklady"];

        private string SettingsPath => Path.Combine( storage.RootPath, "library.json" );

        public LibrarySettings? GetSettings() =>
            File.Exists( SettingsPath ) ? JsonSerializer.Deserialize<LibrarySettings>( File.ReadAllText( SettingsPath ) ) : null;

        /// <summary>Returns the normalized relative path, or null when the folder does not exist inside the library.</summary>
        public string? FindFolder( string? folder )
        {
            if( storage.LibraryPath == null )
            {
                return null;
            }
            string[] segments = ( folder ?? "" ).Split( '/', StringSplitOptions.RemoveEmptyEntries );
            if( segments.Any( s => IsSystemFolder( s ) || s != MediaStorage.GetFileName( s ) ) )
            {
                return null;
            }
            string path = string.Join( '/', segments );
            return Directory.Exists( Path.Combine( storage.LibraryPath, path ) ) ? path : null;
        }

        public async Task<List<LibraryFolder>> GetFoldersAsync( string root )
        {
            LibrarySettings? settings = GetSettings();
            HashSet<string> imported = ( await GetImportedAsync() ).Select( e => e.VideoPath! ).ToHashSet( StringComparer.Ordinal );
            return GetFolderNames( root )
                .Select( n => (Name: n, Videos: FindVideos( root, n )) )
                .Where( f => f.Name != LooseFiles || f.Videos.Count > 0 )
                .Select( f => new LibraryFolder( f.Name, GetSeriesName( root, f.Name ), f.Videos.Count,
                    f.Videos.Count( v => imported.Contains( MediaStorage.LibraryPrefix + v ) ),
                    settings?.Folder == root ? !settings.Excluded.Contains( f.Name ) : !UnsortedFolders.Contains( f.Name.ToLowerInvariant() ) ) )
                .ToList();
        }

        /// <summary>Remembers the chosen folder and imports everything in it except the excluded subfolders.</summary>
        public Task<int> SelectAsync( string root, IEnumerable<string> selected, string userId, Action<LibraryProgress> report, CancellationToken token )
        {
            var settings = new LibrarySettings
            {
                Folder = root,
                UserId = userId,
                Excluded = GetFolderNames( root ).Except( selected ).ToHashSet(),
                Processed = GetSettings()?.Processed ?? []
            };
            SaveSettings( settings );
            return ImportAsync( settings, false, report, token );
        }

        /// <summary>Imports files added since the last scan.</summary>
        public async Task<int> ScanAsync( Action<LibraryProgress> report, CancellationToken token )
        {
            LibrarySettings? settings = GetSettings();
            return settings == null || FindFolder( settings.Folder ) == null ? 0 : await ImportAsync( settings, true, report, token );
        }

        private async Task<int> ImportAsync( LibrarySettings settings, bool automatic, Action<LibraryProgress> report, CancellationToken token )
        {
            List<AnimeEpisodeModel> imported = await GetImportedAsync();
            HashSet<string> known = imported.Select( e => e.VideoPath! ).ToHashSet( StringComparer.Ordinal );
            int count = 0;
            int done = 0;

            // "Overlord 1s" a "Overlord 2s" jsou sezóny jedné série
            var series = GetFolderNames( settings.Folder )
                .Where( n => !settings.Excluded.Contains( n ) )
                .GroupBy( n => GetSeriesName( settings.Folder, n ), StringComparer.OrdinalIgnoreCase )
                .ToList();
            foreach( var group in series )
            {
                token.ThrowIfCancellationRequested();
                report( new LibraryProgress( true, done++, series.Count, group.Key, count ) );
                List<string> all = group.SelectMany( n => FindVideos( settings.Folder, n ) ).ToList();
                List<string> videos = all
                    .Where( v => !known.Contains( MediaStorage.LibraryPrefix + v ) )
                    .Where( v => !automatic || ( !settings.Processed.Contains( v ) && IsComplete( v ) ) )
                    .ToList();
                if( videos.Count == 0 )
                {
                    continue;
                }

                HashSet<string> paths = all.Select( v => MediaStorage.LibraryPrefix + v ).ToHashSet( StringComparer.Ordinal );
                int? animeId = imported.FirstOrDefault( e => paths.Contains( e.VideoPath! ) )?.AnimeId;
                AnimeModel? anime = animeId == null ? null : await context.Animes.FindAsync( animeId );
                if( anime == null )
                {
                    anime = new AnimeModel { Name = group.Key, Description = "Importováno z knihovny.", CountryOfOrigin = "Japan", CreaterId = settings.UserId };
                    context.Animes.Add( anime );
                    await context.SaveChangesAsync( token );
                }
                List<AnimeEpisodeModel> added = CreateEpisodes( anime.Id, settings, videos, imported.Where( e => e.AnimeId == anime.Id ) ).ToList();
                context.Episodes.AddRange( added );
                await context.SaveChangesAsync( token );

                // Každá série se ukládá zvlášť, aby se objevila hned a přerušený import nezačínal od začátku
                settings.Processed.UnionWith( videos );
                SaveSettings( settings );
                // Po smazání databáze se čísla dílů opakují, převedené video by patřilo jinému dílu
                added.ForEach( e => storage.DeleteGenerated( e.Id ) );
                added.ForEach( e => processor.QueueSubtitles( e.Id ) );
                artwork.Wake();
                count += added.Count;
            }
            report( new LibraryProgress( true, series.Count, series.Count, null, count ) );
            return count;
        }

        private IEnumerable<AnimeEpisodeModel> CreateEpisodes( int animeId, LibrarySettings settings, List<string> videos, IEnumerable<AnimeEpisodeModel> existing )
        {
            var lastEpisode = existing.GroupBy( e => e.Season ).ToDictionary( g => g.Key, g => g.Max( e => e.EpisodeNumber ) );
            foreach( string video in videos )
            {
                (int season, int? parsedNumber) = ParseEpisode( settings.Folder == "" ? video : video[( settings.Folder.Length + 1 )..] );
                int number = parsedNumber ?? lastEpisode.GetValueOrDefault( season ) + 1;
                lastEpisode[season] = Math.Max( number, lastEpisode.GetValueOrDefault( season ) );
                yield return new AnimeEpisodeModel
                {
                    AnimeId = animeId,
                    Name = Path.GetFileNameWithoutExtension( video ),
                    Season = season,
                    EpisodeNumber = number,
                    VideoPath = MediaStorage.LibraryPrefix + video,
                    Subtitles = FindSubtitles( video, settings.UserId )
                };
            }
        }

        private Task<List<AnimeEpisodeModel>> GetImportedAsync() => context.Episodes.AsNoTracking()
            .Where( e => e.VideoPath != null && e.VideoPath.StartsWith( MediaStorage.LibraryPrefix ) )
            .ToListAsync();

        private void SaveSettings( LibrarySettings settings )
        {
            string temporary = SettingsPath + ".tmp";
            File.WriteAllText( temporary, JsonSerializer.Serialize( settings ) );
            File.Move( temporary, SettingsPath, true );
        }

        private List<string> GetFolderNames( string root ) =>
            Directory.EnumerateDirectories( Path.Combine( storage.LibraryPath!, root ), "*", TopOnly )
                .Select( d => Path.GetFileName( d ) )
                .Where( n => !IsSystemFolder( n ) )
                .Order( StringComparer.CurrentCultureIgnoreCase )
                .Prepend( LooseFiles )
                .ToList();

        /// <summary>Series name without tags and season, for example "Overlord 2s [1080p]" is "Overlord".</summary>
        private string GetSeriesName( string root, string folder )
        {
            string name = folder == LooseFiles ? "" : Clean( folder );
            name = Spaces().Replace( RomanSeason().Replace( Season().Replace( name, " " ), " " ), " " ).Trim( ' ', '-', '.', ',' );
            // Složka "Season 1" přímo ve vybrané složce: sérií je vybraná složka
            return name != "" ? name : root != "" ? root.Split( '/' )[^1] : folder == LooseFiles ? "Nezařazené" : folder;
        }

        // Rozkopírovaný soubor se přidá až při dalším průchodu
        private bool IsComplete( string video ) =>
            File.GetLastWriteTimeUtc( Path.Combine( storage.LibraryPath!, video ) ) < DateTime.UtcNow.AddMinutes( -5 );

        /// <summary>Reads the season and episode number from a relative path such as "Show/Season 2/[Group] Show - 05 [1080p].mkv".</summary>
        public static (int Season, int? Episode) ParseEpisode( string relativePath )
        {
            string[] segments = relativePath.Split( '/' );
            string name = Clean( Path.GetFileNameWithoutExtension( segments[^1] ) );

            Match both = SeasonAndEpisode().Match( name );
            if( both.Success )
            {
                int[] numbers = both.Groups.Values.Skip( 1 ).Where( g => g.Success ).Select( g => int.Parse( g.Value ) ).ToArray();
                return (Math.Max( 1, numbers[0] ), numbers[1]);
            }

            int season = FindSeason( name ) ?? segments[..^1].Reverse().Select( s => FindSeason( Clean( s ) ) ).FirstOrDefault( s => s != null ) ?? 1;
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
            if( match.Success )
            {
                return Math.Max( 1, int.Parse( match.Groups.Values.Skip( 1 ).First( g => g.Success ).Value ) );
            }
            match = RomanSeason().Match( text );
            return match.Success ? Array.IndexOf( RomanNumbers, match.Groups[1].Value ) + 1 : null;
        }

        /// <summary>Episode name without release tags; names entered by the user stay as they are.</summary>
        public static string GetDisplayName( AnimeEpisodeModel episode )
        {
            if( episode.VideoPath?.StartsWith( MediaStorage.LibraryPrefix ) != true || Path.GetFileNameWithoutExtension( MediaStorage.GetFileName( episode.VideoPath ) ) != episode.Name )
            {
                return episode.Name;
            }
            string name = Spaces().Replace( Clean( episode.Name ), " " ).Trim( ' ', '-', '.' );
            return name.Any( char.IsLetter ) ? name : $"Díl {episode.EpisodeNumber}";
        }

        /// <summary>Series title from a file name, for example "[Group] Show S2 - 05 [1080p].mkv" is "Show".</summary>
        public static string GetTitle( string path )
        {
            string name = Quality().Replace( Clean( Path.GetFileNameWithoutExtension( MediaStorage.GetFileName( path ) ) ), " " );
            foreach( Regex regex in new[] { SeasonAndEpisode(), TitleEnd(), Season(), RomanSeason() } )
            {
                Match match = regex.Match( name );
                if( match.Success )
                {
                    name = name[..match.Index];
                }
            }
            return Spaces().Replace( name.Replace( '.', ' ' ), " " ).Trim( ' ', '-', ',' );
        }

        private static string Clean( string name ) => Tags().Replace( name, " " ).Replace( '_', ' ' ).Trim();

        private List<string> FindVideos( string root, string folder ) =>
            Directory.EnumerateFiles( Path.Combine( storage.LibraryPath!, root, folder == LooseFiles ? "" : folder ), "*", folder == LooseFiles ? TopOnly : Recursive )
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
                    Language = MediaStorage.NormalizeLanguage( Path.GetFileNameWithoutExtension( f )[baseName.Length..].TrimStart( '.' ) ),
                    Path = MediaStorage.LibraryPrefix + Path.GetRelativePath( storage.LibraryPath!, f ).Replace( '\\', '/' ),
                    UplouderId = userId
                } )
                .ToList();
        }

        // #recycle, @eaDir and hidden folders on Synology
        private static bool IsSystemFolder( string name ) => name.StartsWith( '#' ) || name.StartsWith( '@' ) || name.StartsWith( '.' );

        [GeneratedRegex( @"\[[^\]]*\]|\([^)]*\)" )]
        private static partial Regex Tags();

        [GeneratedRegex( @"\bS(\d{1,2})[ ._-]*E(\d{1,4})|\b(\d{1,2})s[ ._-]*(?:e|ep|d[ií]l)?[ ._-]*(\d{1,4})\b(?![pi]\b)|\b(\d{1,2})x(\d{2,3})\b", RegexOptions.IgnoreCase )]
        private static partial Regex SeasonAndEpisode();

        [GeneratedRegex( @"\b(?:S|season[ ._-]*|s[eé]rie[ ._-]*)(\d{1,2})\b|\b(\d{1,2})s\b|\b(\d{1,2})(?:st|nd|rd|th)[ ._-]+season\b|\b(\d{1,2})\.?[ _-]*(?:s[eé]rie|[rř]ada)\b", RegexOptions.IgnoreCase )]
        private static partial Regex Season();

        private static readonly string[] RomanNumbers = ["I", "II", "III", "IV", "V", "VI"];

        // "Overlord II - 02"; samotné I a V by se pletlo s názvy
        [GeneratedRegex( @"(?<=\w )(II|III|IV|VI)(?= *(?:-|$))" )]
        private static partial Regex RomanSeason();

        [GeneratedRegex( @"[ ._]-[ ._]*\d{1,4}(?:v\d)?\b|\b(?:E|ep|episode|epizoda|d[ií]l)[ ._-]*\d{1,4}\b|[ ._]\d{1,4}(?:v\d)?[ ._-]*$", RegexOptions.IgnoreCase )]
        private static partial Regex TitleEnd();

        [GeneratedRegex( @" {2,}" )]
        private static partial Regex Spaces();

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
