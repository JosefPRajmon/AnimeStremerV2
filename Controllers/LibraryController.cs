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
        public async Task<IActionResult> Index()
        {
            ViewData["Configured"] = storage.LibraryPath != null;
            return View( await library.GetFoldersAsync() );
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Import( List<string> folders )
        {
            int count = 0;
            foreach( string folder in folders.Distinct() )
            {
                count += await library.ImportAsync( folder, userManager.GetUserId( User )! );
            }
            TempData["Message"] = $"Přidáno epizod: {count}";
            return RedirectToAction( nameof( Index ) );
        }
    }
}
