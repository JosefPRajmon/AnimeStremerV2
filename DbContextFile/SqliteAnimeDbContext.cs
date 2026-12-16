using Microsoft.EntityFrameworkCore;

namespace AnimeStreamerV2.DbContextFile
{
    /// <summary>
    /// SQLite variant of the context. It exists so that SQLite can have its own set of migrations (Migrations/Sqlite).
    /// </summary>
    public class SqliteAnimeDbContext( DbContextOptions<SqliteAnimeDbContext> options ) : AnimeDbContext( options );
}
