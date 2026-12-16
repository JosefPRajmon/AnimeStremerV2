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
    public class LibraryController( LibraryService library, MediaStorage storage, UserManager<ApplicationUser> userManager ) : Controller
    {
        public async Task<IActionResult> Index( string? path )
        {
            ViewData["Configured"] = storage.LibraryPath != null;
            LibrarySettings? settings = library.GetSettings();
            ViewData["Current"] = settings?.Folder;
            string root = library.FindFolder( path ?? settings?.Folder ) ?? "";
            ViewData["Path"] = root;
            return View( storage.LibraryPath == null ? [] : await library.GetFoldersAsync( root ) );
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Import( string? path, List<string> folders )
        {
            string? root = library.FindFolder( path );
            if( root == null )
            {
                return NotFound();
            }
            int count = await library.SelectAsync( root, folders, userManager.GetUserId( User )! );
            TempData["Message"] = $"Hotovo, přidáno epizod: {count}. Nové díly se budou přidávat samy.";
            return RedirectToAction( nameof( Index ) );
        }
    }
}
