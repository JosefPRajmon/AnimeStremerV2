using AnimePlayerV2.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using test.Models.AdminSystem;

namespace AnimeStreamerV2.Controllers
{
    /// <summary>
    /// Imports series from the configured library folder.
    /// </summary>
    [Authorize( Roles = "Admin" )]
    public class LibraryController( LibraryService library, MediaStorage storage, LibraryWatcher watcher, UserManager<ApplicationUser> userManager ) : Controller
    {
        public async Task<IActionResult> Index( string? path )
        {
            ViewData["Configured"] = storage.LibraryPath != null;
            LibrarySettings? settings = library.GetSettings();
            ViewData["Current"] = settings?.Folder;
            string root = library.FindFolder( path ?? settings?.Folder ) ?? "";
            ViewData["Path"] = root;
            ViewData["Progress"] = watcher.Progress;
            // Při importu se složky znovu neprocházejí, zbytečně by ho to brzdilo
            return View( storage.LibraryPath == null || watcher.Progress.Running ? [] : await library.GetFoldersAsync( root ) );
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult Import( string? path, List<string> folders )
        {
            string? root = library.FindFolder( path );
            if( root == null )
            {
                return NotFound();
            }
            watcher.Start( root, folders, userManager.GetUserId( User )! );
            return RedirectToAction( nameof( Index ) );
        }

        public IActionResult Status( [FromServices] MediaProcessor processor, [FromServices] ArtworkService artwork ) => Json( new
        {
            import = watcher.Progress,
            artwork = artwork.Working,
            covers = artwork.RemainingCovers,
            thumbnails = artwork.RemainingThumbnails,
            subtitles = processor.Remaining
        } );
    }
}
