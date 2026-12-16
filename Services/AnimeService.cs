using AnimePlayerV2.Models;
using AnimeStreamerV2.DbContextFile;
using AnimeStreamerV2.Models;
using Microsoft.EntityFrameworkCore;

namespace AnimePlayerV2.Services
{
    public class AnimeService
    {
        private readonly AnimeDbContext _context;
        private readonly MediaStorage _storage;

        public AnimeService( AnimeDbContext context, MediaStorage storage )
        {
            _context = context;
            _storage = storage;
        }
        public async Task<List<AnimeModel>> GetAnimesFromUserAsync( string UserId = "null" )
        {
            if( UserId != "null" )
            {
                return await _context.Animes.Where( anime => anime.CreaterId == UserId ).ToListAsync();
            }
            else
            {
                return await _context.Animes.Include( a => a.Categories ).ToListAsync();
            }
        }

        public async Task<List<AnimeModel>> AddTimeSpendToEpisodesAsync( List<AnimeModel> animes, string userId )
        {
            // Dva dotazy pro všechny série, samostatný dotaz na každý díl by stránku u velké knihovny výrazně zpomalil
            List<int> ids = animes.Select( a => a.Id ).ToList();
            ILookup<int, AnimeEpisodeModel> episodes = ( await _context.Episodes.AsNoTracking().Where( e => ids.Contains( e.AnimeId ) ).ToListAsync() ).ToLookup( e => e.AnimeId );
            var progress = ( await _context.WatchProgresses.Where( wp => wp.UserId == userId ).Select( wp => new { wp.EpisodeId, wp.Timestamp } ).ToListAsync() )
                .ToLookup( wp => wp.EpisodeId, wp => wp.Timestamp.TotalSeconds );
            foreach( AnimeModel anime in animes )
            {
                anime.Episodes = episodes[anime.Id].ToList();
                foreach( AnimeEpisodeModel episode in anime.Episodes )
                {
                    episode.WatchProgress = progress[episode.Id].FirstOrDefault();
                }
            }
            return animes;
        }
        public async Task<AnimeModel> AddTimeSpendToEpisodeAsnc( AnimeModel anime, string userId )
        {
            List<AnimeModel> AnimeList = await AddTimeSpendToEpisodesAsync(new List<AnimeModel>() { anime }, userId);
            return AnimeList.First();
        }

        public async Task<AnimeModel?> GetAnimeAsync( int? animeId, string include = "" )
        {
            switch( include )
            {
                case "episodes":
                    return await _context.Animes
                        .Include( a => a.Episodes )
                        .FirstOrDefaultAsync( m => m.Id == animeId );
                case "category":
                    return await _context.Animes
                        .Include( a => a.Categories )
                        .FirstOrDefaultAsync( m => m.Id == animeId );
                case "categoryAndEpisode":
                    return await _context.Animes
                        .Include( a => a.Categories )
                        .Include( a => a.Episodes )
                        .FirstOrDefaultAsync( m => m.Id == animeId );
                default:
                    return await _context.Animes
                        .FirstOrDefaultAsync( m => m.Id == animeId );
            }
        }
        public async Task<List<Category>> GetAllCategoriesAsync()
        {
            return await _context.Categories.ToListAsync();
        }
        public async Task<Boolean> CreateNewAnimeAsync( AnimeModel anime, IFormFile AnimeIcon )
        {
            MediaStorage.ValidateFileName( AnimeIcon.FileName, "image" );
            _context.Add( anime );
            await _context.SaveChangesAsync();

            await AddIcon( anime, AnimeIcon );
            _context.Update( anime );
            await _context.SaveChangesAsync();
            return true;
        }

        /// <summary>
        /// Adds an icon to the specified anime.
        /// </summary>
        /// <param name="anime">The anime model.</param>
        /// <param name="AnimeIcon">The icon file to add.</param>
        public async Task AddIcon( AnimeModel anime, IFormFile AnimeIcon )
        {
            string fileName = MediaStorage.ValidateFileName( AnimeIcon.FileName, "image" );
            var directory = Path.Combine(_storage.RootPath, $"{anime.Id}");
            Directory.CreateDirectory( directory );
            var filePath = Path.Combine(directory, fileName);

            using( var stream = new FileStream( filePath, FileMode.Create ) )
            {
                await AnimeIcon.CopyToAsync( stream );
            }
            anime.IconPath = $"anime/{anime.Id}/{Uri.EscapeDataString( fileName )}";
        }
        public async Task UpdateAnimeAsync( AnimeEditViewModel viewModel, AnimeModel animeToUpdate, List<int> SelectedCategoryIds )
        {
            // Update basic properties
            animeToUpdate.Name = viewModel.Anime.Name;
            animeToUpdate.Description = viewModel.Anime.Description;
            animeToUpdate.Rating = viewModel.Anime.Rating;
            animeToUpdate.IconPath = viewModel.Anime.IconPath ?? animeToUpdate.IconPath;

            // Update categories
            animeToUpdate.Categories.Clear();
            if( SelectedCategoryIds != null )
            {
                var selectedCategories = await _context.Categories
                            .Where(c => SelectedCategoryIds.Contains(c.Id))
                            .ToListAsync();
                animeToUpdate.Categories = selectedCategories;
            }

            _context.Update( animeToUpdate );
            await _context.SaveChangesAsync();
        }
        public async Task RemoveAnimeAsync( AnimeModel anime )
        {
            List<AnimeEpisodeModel> episodes = await _context.Episodes.Where( e => e.AnimeId == anime.Id ).ToListAsync();
            _context.Episodes.RemoveRange( episodes );
            _context.Animes.Remove( anime );
            await _context.SaveChangesAsync();
            episodes.ForEach( e => _storage.DeleteGenerated( e.Id ) );
        }
    }
}
