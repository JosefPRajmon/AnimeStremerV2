using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using test.Models.AdminSystem;

namespace test.Controllers
{
    /// <summary>
    /// Lets administrators assign roles to users.
    /// </summary>
    [Authorize( Roles = "Admin" )]
    public class UserAdminController : Controller
    {
        private readonly UserManager<ApplicationUser> _userManager;

        public UserAdminController( UserManager<ApplicationUser> userManager )
        {
            _userManager = userManager;
        }

        public async Task<IActionResult> Index()
        {
            var model = new List<UserRolesViewModel>();
            foreach( ApplicationUser user in await _userManager.Users.OrderBy( u => u.UserName ).ToListAsync() )
            {
                model.Add( new UserRolesViewModel( user.Id, user.UserName ?? user.Id, await _userManager.GetRolesAsync( user ) ) );
            }
            return View( model );
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> AssignRole( string userId, string roleName )
        {
            if( !DbInitializer.RoleNames.Contains( roleName ) )
            {
                return BadRequest();
            }

            var user = await _userManager.FindByIdAsync( userId );
            if( user == null )
            {
                return NotFound();
            }

            var result = await _userManager.AddToRoleAsync( user, roleName );
            TempData["Message"] = result.Succeeded
                ? $"{user.UserName}: role {roleName} přidána."
                : string.Join( " ", result.Errors.Select( e => e.Description ) );
            return RedirectToAction( nameof( Index ) );
        }
    }

    public record UserRolesViewModel( string Id, string Name, IList<string> Roles );
}
