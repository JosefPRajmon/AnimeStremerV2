using AnimeStreamerV2.Controllers;
using AnimeStreamerV2.DbContextFile;
using AnimeStreamerV2.Models;
using Microsoft.EntityFrameworkCore;


namespace AnimePlayerV2.Services
{
    public class EpisodeService
    {

        private readonly AnimeDbContext _context;
        private readonly MediaStorage _storage;
        private readonly MediaProcessor _processor;
        private readonly ArtworkService _artwork;
        public AnimeService _animeService { get; set; }

        public EpisodeService( AnimeDbContext context, MediaStorage storage, AnimeService animeService, MediaProcessor processor, ArtworkService artwork )
        {

            _context = context;
            _storage = storage;
            _processor = processor;
            _artwork = artwork;

            _animeService = animeService;
        }

        public async Task<List<AnimeEpisodeModel>> GetEpisodesByAnimeIdAsync( int animeId )
        {
            return await _context.Episodes.Where( e => e.AnimeId == animeId ).ToListAsync();
        }

        public async Task<List<AnimeEpisodeModel>> GetEpisodesByIDAsync( int id, string includes = "" )
        {
            switch( includes )
            {
                case "subtitles":
                    return _context.Episodes.Where( a => a.Id == id ).Include( epi => epi.Subtitles ).ToList();
                default:
                    return _context.Episodes.Where( a => a.Id == id ).ToList();
            }

        }
        public async Task<AnimeEpisodeModel?> GetEpisodeByIDAsync( int id, string includes = "" )
        {

            return ( await GetEpisodesByIDAsync( id, includes ) ).FirstOrDefault();

        }
        public async Task InsertNewEpisodeAsync( AnimeEpisodeModel episode )
        {
            _context.Episodes.Add( episode );
            await _context.SaveChangesAsync();
        }
        public async Task<Exception?> UpdateEpisodeAsync( AnimeEpisodeModel episode )
        {
            try
            {
                _context.Episodes.Update( episode );
                await _context.SaveChangesAsync();
                return null;
            }
            catch( Exception e )
            {
                return e;
            }

        }
        public async Task DeleteEpisodeAsync( AnimeEpisodeModel episode )
        {
            _context.Episodes.Remove( episode );
            await _context.SaveChangesAsync();
            _storage.DeleteGenerated( episode.Id );
        }
        public async Task SaveFileChunkAsync( IFormFile chunk, int chunkIndex, int totalChunks, int id, string fileType, string? language = null )
        {
            string type = fileType.ToLowerInvariant();
            string fileName = MediaStorage.ValidateFileName( chunk.FileName, type );
            var filePath = _storage.GetChunkPath( id, type, language, fileName, chunkIndex );

            using( var stream = new FileStream( filePath, FileMode.Create ) )
            {
                await chunk.CopyToAsync( stream );
            }
        }
        public async Task<string> SaveFileFromChunkAsync( MergeRequest request, AnimeEpisodeModel episode, string userId )
        {
            string fileType = request.FileType.ToLowerInvariant();
            string fileName = MediaStorage.ValidateFileName( request.FileName, fileType );
            string[] chunks = Enumerable.Range( 0, Math.Clamp( request.TotalChunks, 0, 100_000 ) )
                .Select( i => _storage.GetChunkPath( request.EpisodeId, fileType, request.Language, fileName, i ) )
                .ToArray();
            if( chunks.Length == 0 || !chunks.All( File.Exists ) )
            {
                throw new InvalidUploadException( "Nahrávání není kompletní, zkuste to znovu." );
            }

            string directory = Path.Combine(_storage.RootPath, episode.Id.ToString(), fileType == "video" ? "" : "subtitle");
            Directory.CreateDirectory( directory );
            string outputPath = Path.Combine(directory, fileName);

            using( var outputStream = new FileStream( outputPath, FileMode.Create ) )
            {
                foreach( string chunkPath in chunks )
                {
                    using( var inputStream = new FileStream( chunkPath, FileMode.Open ) )
                    {
                        await inputStream.CopyToAsync( outputStream );
                    }
                    System.IO.File.Delete( chunkPath );
                }
            }

            if( fileType == "video" )
            {
                _storage.DeleteGenerated( episode.Id );
                episode.EpisodeIcon = null;
                await _context.Entry( episode ).Collection( e => e.Subtitles ).LoadAsync();
                episode.Subtitles.RemoveAll( s => s.Path.StartsWith( "embedded_" ) );
                // Ukládá se jen název, aby šla složka s médii přesunout
                episode.VideoType = Path.GetExtension( fileName );
                episode.VideoPath = Path.GetFileNameWithoutExtension( fileName );
            }
            else if( fileType == "subtitle" )
            {
                SubtitleModel? subtitle = null;
                if( int.TryParse( request.SubId, out int subId ) )
                {
                    subtitle = await _context.Subtitles.FirstOrDefaultAsync( s => s.Id == subId && s.AnimeEpisodeModelId == episode.Id );
                }
                if( subtitle == null )
                {
                    subtitle = new SubtitleModel();
                    episode.Subtitles.Add( subtitle );
                }

                subtitle.AnimeEpisodeModelId = episode.Id;
                subtitle.Language = request.Language ?? "";
                subtitle.Path = fileName;
                subtitle.UplouderId = userId;
                subtitle.Version = string.IsNullOrWhiteSpace( request.Version ) ? "1.0" : request.Version;
            }

            await _context.SaveChangesAsync();
            if( fileType == "video" )
            {
                _processor.QueueSubtitles( episode.Id );
                _artwork.Wake();
            }
            return fileType;
        }
        public async Task<AnimeEpisodeModel> AutoCreateNameAsync( string nameAutoCreateString, AnimeEpisodeModel episode )
        {
            episode.NameAutoCreate = bool.TryParse( nameAutoCreateString, out bool autoCreate ) && autoCreate;
            if( episode.NameAutoCreate )
            {
                AnimeModel animeEpisode = await _animeService.GetAnimeAsync(episode.AnimeId,"subtitles");//await _context.Animes.Where(a => a.Id==episode.AnimeId).FirstOrDefaultAsync();
                episode.Name = $"{animeEpisode.Name} S:{episode.Season} E:{episode.EpisodeNumber}";
            }
            return episode;
        }
    }
}
