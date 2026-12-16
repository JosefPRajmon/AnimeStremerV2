using Microsoft.AspNetCore.StaticFiles;

namespace AnimePlayerV2.Services
{
    /// <summary>
    /// Resolves and validates paths of uploaded videos, subtitles and icons.
    /// The root folder is configurable (Media:RootPath), so it can live outside the application, e.g. in a NAS shared folder.
    /// </summary>
    public class MediaStorage
    {
        private static readonly HashSet<string> VideoExtensions = new( StringComparer.OrdinalIgnoreCase ) { ".mp4", ".m4v", ".webm", ".mkv", ".mov", ".ogv" };
        private static readonly HashSet<string> SubtitleExtensions = new( StringComparer.OrdinalIgnoreCase ) { ".ass", ".ssa", ".srt", ".vtt" };

        private static readonly Dictionary<string, string> ImageTypes = new( StringComparer.OrdinalIgnoreCase )
        {
            [".png"] = "image/png",
            [".jpg"] = "image/jpeg",
            [".jpeg"] = "image/jpeg",
            [".gif"] = "image/gif",
            [".webp"] = "image/webp",
            [".avif"] = "image/avif"
        };

        private static readonly Dictionary<string, string> VideoTypes = new( StringComparer.OrdinalIgnoreCase )
        {
            [".mp4"] = "video/mp4",
            [".m4v"] = "video/mp4",
            [".webm"] = "video/webm",
            [".mkv"] = "video/x-matroska",
            [".mov"] = "video/quicktime",
            [".ogv"] = "video/ogg"
        };

        /// <summary>Marks stored paths that point into the read-only library instead of the upload folder.</summary>
        public const string LibraryPrefix = "library:";

        public const string ThumbnailName = "thumb.jpg";

        public MediaStorage( IConfiguration configuration, IWebHostEnvironment environment )
        {
            string? configured = configuration["Media:RootPath"];
            RootPath = Path.GetFullPath( string.IsNullOrWhiteSpace( configured )
                ? Path.Combine( environment.ContentRootPath, "wwwroot", "anime" )
                : configured );
            TempPath = Path.Combine( RootPath, ".temp" );
            Directory.CreateDirectory( RootPath );
            Directory.CreateDirectory( TempPath );

            string? library = configuration["Library:RootPath"];
            LibraryPath = !string.IsNullOrWhiteSpace( library ) && Directory.Exists( library ) ? Path.GetFullPath( library ) : null;
        }

        public string RootPath { get; }
        public string TempPath { get; }
        public string? LibraryPath { get; }

        public static bool IsVideo( string path ) => VideoExtensions.Contains( Path.GetExtension( path ) );

        public static bool IsImage( string path ) => ImageTypes.ContainsKey( Path.GetExtension( path ) );

        /// <summary>The player renders subtitles with libass, which reads only these formats.</summary>
        public static bool IsPlayableSubtitle( string path ) => Path.GetExtension( path ).ToLowerInvariant() is ".ass" or ".ssa";

        /// <summary>Only images may be served as static files; videos and subtitles go through authorized endpoints.</summary>
        public static FileExtensionContentTypeProvider ImageContentTypes => new( ImageTypes );

        public static string GetVideoContentType( string path ) =>
            VideoTypes.GetValueOrDefault( Path.GetExtension( path ), "application/octet-stream" );

        /// <summary>Returns the last path segment regardless of the separator (older records contain Windows paths).</summary>
        public static string GetFileName( string path ) => path.Split( '/', '\\' ).Last();

        public string GetVideoPath( int episodeId, string videoPath, string? videoType ) =>
            GetLibraryPath( videoPath ) ?? Path.Combine( RootPath, episodeId.ToString(), GetFileName( videoPath ) + videoType );

        public string GetSubtitlePath( int episodeId, string subtitlePath ) =>
            GetLibraryPath( subtitlePath ) ?? Path.Combine( RootPath, episodeId.ToString(), "subtitle", GetFileName( subtitlePath ) );

        /// <summary>Converted copy of the video; when it exists, it is played instead of the original.</summary>
        public string GetConvertedPath( int episodeId ) => Path.Combine( RootPath, episodeId.ToString(), "converted", "video.mp4" );

        public string GetFontsPath( int episodeId ) => Path.Combine( RootPath, episodeId.ToString(), "fonts" );

        public string GetThumbnailPath( int episodeId ) => Path.Combine( RootPath, episodeId.ToString(), ThumbnailName );

        /// <summary>Marks episodes whose embedded subtitles were already extracted.</summary>
        public string GetProcessedMarkerPath( int episodeId ) => Path.Combine( RootPath, episodeId.ToString(), ".processed" );

        /// <summary>Removes files generated from the video. Originals are kept.</summary>
        public void DeleteGenerated( int episodeId )
        {
            foreach( string directory in new[] { Path.GetDirectoryName( GetConvertedPath( episodeId ) )!, GetFontsPath( episodeId ) } )
            {
                if( Directory.Exists( directory ) )
                {
                    Directory.Delete( directory, true );
                }
            }
            foreach( string file in new[] { GetThumbnailPath( episodeId ), GetProcessedMarkerPath( episodeId ) } )
            {
                if( File.Exists( file ) )
                {
                    File.Delete( file );
                }
            }
        }

        public static string NormalizeLanguage( string language ) => language.Trim().ToLowerInvariant() switch
        {
            "cs" or "cz" or "cze" or "ces" => "cs",
            "en" or "eng" => "envb",
            "ja" or "jp" or "jpn" => "ja",
            "" or "und" => "neznámý",
            string other => other
        };

        private string? GetLibraryPath( string storedPath )
        {
            if( LibraryPath == null || !storedPath.StartsWith( LibraryPrefix, StringComparison.Ordinal ) )
            {
                return null;
            }
            string fullPath = Path.GetFullPath( Path.Combine( LibraryPath, storedPath[LibraryPrefix.Length..] ) );
            return fullPath.StartsWith( Path.TrimEndingDirectorySeparator( LibraryPath ) + Path.DirectorySeparatorChar, StringComparison.Ordinal ) ? fullPath : null;
        }

        /// <summary>Validates an uploaded file name and throws when it is not acceptable.</summary>
        public static string ValidateFileName( string fileName, string fileType )
        {
            HashSet<string> allowed = fileType switch
            {
                "video" => VideoExtensions,
                "subtitle" => SubtitleExtensions,
                "image" => ImageTypes.Keys.ToHashSet( StringComparer.OrdinalIgnoreCase ),
                _ => throw new InvalidUploadException( "Neznámý typ souboru." )
            };

            string name = fileName ?? "";
            if( name.Length is 0 or > 180
                || name != GetFileName( name )
                || name.StartsWith( '.' )
                || name.Any( c => char.IsControl( c ) || "<>:\"|?*".Contains( c ) ) )
            {
                throw new InvalidUploadException( "Neplatný název souboru." );
            }
            if( !allowed.Contains( Path.GetExtension( name ) ) )
            {
                throw new InvalidUploadException( $"Nepodporovaná přípona souboru: {Path.GetExtension( name )}" );
            }
            return name;
        }

        public string GetChunkPath( int episodeId, string fileType, string? language, string fileName, int index )
        {
            string lang = language ?? "";
            if( lang.Length > 20 || !lang.All( c => char.IsAsciiLetterOrDigit( c ) || c is '-' or '_' ) )
            {
                throw new InvalidUploadException( "Neplatný jazyk titulků." );
            }
            if( index < 0 )
            {
                throw new InvalidUploadException( "Neplatné pořadí části souboru." );
            }
            return Path.Combine( TempPath, $"{episodeId}_{fileType}_{lang}_{fileName}_{index}" );
        }
    }

    public class InvalidUploadException( string message ) : Exception( message );
}
