using Microsoft.AspNetCore.Identity;

namespace test.Models.AdminSystem
{
    public static class DbInitializer
    {
        public static readonly string[] RoleNames = { "Admin", "SubtitleCreator", "ContentCreator", "User" };

        public static async Task SeedRoles( RoleManager<IdentityRole> roleManager )
        {
            foreach( var roleName in RoleNames )
            {
                if( !await roleManager.RoleExistsAsync( roleName ) )
                {
                    await roleManager.CreateAsync( new IdentityRole( roleName ) );
                }
            }
        }

        /// <summary>
        /// Creates the first administrator from Admin:Email and Admin:Password. Does nothing once any administrator exists.
        /// </summary>
        public static async Task SeedAdmin( UserManager<ApplicationUser> userManager, IConfiguration configuration, ILogger logger )
        {
            if( ( await userManager.GetUsersInRoleAsync( "Admin" ) ).Count > 0 )
            {
                return;
            }

            string? email = configuration["Admin:Email"];
            string? password = configuration["Admin:Password"];
            if( string.IsNullOrWhiteSpace( email ) || string.IsNullOrWhiteSpace( password ) )
            {
                logger.LogWarning( "No administrator exists. Set Admin:Email and Admin:Password to create one." );
                return;
            }

            // An existing account is never promoted: anyone could have registered it with that e-mail.
            var user = new ApplicationUser { UserName = email, Email = email, EmailConfirmed = true };
            IdentityResult result = await userManager.CreateAsync( user, password );
            if( result.Succeeded )
            {
                result = await userManager.AddToRoleAsync( user, "Admin" );
            }
            if( !result.Succeeded )
            {
                throw new InvalidOperationException( "Administrator could not be created: " + string.Join( " ", result.Errors.Select( e => e.Description ) ) );
            }
            logger.LogInformation( "The first administrator was created." );
        }
    }
}
