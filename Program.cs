using AnimePlayerV2.Models;
using AnimePlayerV2.Services;
using AnimeStreamerV2.DbContextFile;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using System.Security.Claims;
using test.Models.AdminSystem;

var builder = WebApplication.CreateBuilder(args);

// Konfigurace připojení k databázi (SqlServer pro vývoj ve Windows, Sqlite pro Docker a NAS)
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection") ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");
bool useSqlite = string.Equals( builder.Configuration["Database:Provider"], "Sqlite", StringComparison.OrdinalIgnoreCase );
if( useSqlite )
{
    builder.Services.AddDbContext<AnimeDbContext, SqliteAnimeDbContext>( options => options.UseSqlite( connectionString ) );
}
else
{
    builder.Services.AddDbContext<AnimeDbContext>( options => options.UseSqlServer( connectionString ) );
}

builder.Services.AddSingleton<MediaStorage>();
builder.Services.AddScoped<AnimeService>();
builder.Services.AddScoped<EpisodeService>();
builder.Services.AddScoped<LibraryService>();
builder.Services.AddSingleton<MediaProcessor>();
builder.Services.AddHostedService( services => services.GetRequiredService<MediaProcessor>() );
builder.Services.AddSingleton<ArtworkService>();
builder.Services.AddHostedService( services => services.GetRequiredService<ArtworkService>() );
builder.Services.AddSingleton<LibraryWatcher>();
builder.Services.AddHostedService( services => services.GetRequiredService<LibraryWatcher>() );

// Klíče pro přihlašovací cookies musí přežít restart kontejneru
string? keysPath = builder.Configuration["DataProtection:KeysPath"];
if( !string.IsNullOrWhiteSpace( keysPath ) )
{
    builder.Services.AddDataProtection().SetApplicationName( "AnimePlayer" ).PersistKeysToFileSystem( new DirectoryInfo( keysPath ) );
}

// Za reverzní proxy (např. Synology) zapnout, jinak by šlo hlavičky podvrhnout
bool behindProxy = builder.Configuration.GetValue<bool>( "ReverseProxy:Enabled" );
if( behindProxy )
{
    builder.Services.Configure<ForwardedHeadersOptions>( options =>
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
    } );
}

// Konfigurace Identity
builder.Services.Configure<IdentityOptions>( options =>
{
    // Nastavení hesla
    options.Password.RequireDigit = true;
    options.Password.RequireLowercase = true;
    options.Password.RequireNonAlphanumeric = true;
    options.Password.RequireUppercase = true;
    options.Password.RequiredLength = 6;
    options.Password.RequiredUniqueChars = 1;

    // Nastavení uzamčení účtu
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes( 5 );
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.AllowedForNewUsers = true;

    // Nastavení uživatele
    options.User.AllowedUserNameCharacters =
    "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._@+";
    options.User.RequireUniqueEmail = false;
} );

builder.Services.AddRazorPages();

builder.Services.ConfigureApplicationCookie( options =>
{
    options.Cookie.HttpOnly = true;
    options.ExpireTimeSpan = TimeSpan.FromMinutes( 5 );
    options.LoginPath = "/Identity/Account/Login";
    options.AccessDeniedPath = "/Identity/Account/AccessDenied";
    options.SlidingExpiration = true;
} );

builder.Services.AddDefaultIdentity<ApplicationUser>( options => options.SignIn.RequireConfirmedAccount = true )
    .AddRoles<IdentityRole>()
    .AddEntityFrameworkStores<AnimeDbContext>();

var app = builder.Build();

if( behindProxy )
{
    app.UseForwardedHeaders();
}

// Configure the HTTP request pipeline.
if( !app.Environment.IsDevelopment() )
{
    app.UseExceptionHandler( "/Identity/Error" );
    app.UseHsts();
}

app.UseHttpsRedirection();

var media = app.Services.GetRequiredService<MediaStorage>();

// Nahraná videa a titulky se nikdy neposílají jako statické soubory, jen ikony
var images = new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider( media.RootPath ),
    RequestPath = "/anime",
    ContentTypeProvider = MediaStorage.ImageContentTypes
};
app.UseStaticFiles( images );
app.UseWhen(
    context => !context.Request.Path.StartsWithSegments( "/anime", out var rest ) || !rest.HasValue || !Path.HasExtension( rest.Value ),
    branch => branch.UseStaticFiles() );

app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet( "/video", async ( int id, AnimeDbContext dbContext ) =>
{
    var episode = await dbContext.Episodes.FindAsync( id );
    if( episode?.VideoPath == null )
    {
        return Results.NotFound();
    }

    string converted = media.GetConvertedPath( id );
    string path = File.Exists( converted ) ? converted : media.GetVideoPath( id, episode.VideoPath, episode.VideoType );
    return File.Exists( path )
        ? Results.File( path, MediaStorage.GetVideoContentType( path ), enableRangeProcessing: true )
        : Results.NotFound();
} ).RequireAuthorization();

app.MapGet( "/allSsubtitles", async ( int id, AnimeDbContext dbContext ) =>
    Results.Json( await dbContext.Subtitles
        .Where( s => s.AnimeEpisodeModelId == id )
        .Select( s => new { s.Id, s.Language, s.Version } )
        .ToListAsync() ) ).RequireAuthorization();

app.MapGet( "/subtitleState", ( int id, MediaProcessor processor ) =>
    Results.Json( new { preparing = processor.PrepareSubtitles( id ), percent = processor.GetSubtitlePercent( id ) } ) ).RequireAuthorization();

app.MapGet( "/subtitles", async ( int id, AnimeDbContext dbContext ) =>
{
    var subtitle = await dbContext.Subtitles.FirstOrDefaultAsync( s => s.Id == id );
    if( subtitle == null )
    {
        return Results.NotFound();
    }

    string path = media.GetSubtitlePath( subtitle.AnimeEpisodeModelId, subtitle.Path );
    return File.Exists( path ) ? Results.File( path, "text/plain" ) : Results.NotFound();
} ).RequireAuthorization();

// Písma přibalená ve videu, bez nich by se stylované titulky vykreslily náhradním písmem
app.MapGet( "/subtitleFonts", async ( int id, AnimeDbContext dbContext ) =>
{
    var subtitle = await dbContext.Subtitles.FirstOrDefaultAsync( s => s.Id == id );
    string directory = media.GetFontsPath( subtitle?.AnimeEpisodeModelId ?? 0 );
    return Results.Json( subtitle == null || !Directory.Exists( directory )
        ? []
        : Directory.GetFiles( directory ).Select( f => $"/subtitleFont?episodeId={subtitle.AnimeEpisodeModelId}&name={Path.GetFileName( f )}" ).ToArray() );
} ).RequireAuthorization();

app.MapGet( "/subtitleFont", ( int episodeId, string name ) =>
{
    string path = Path.Combine( media.GetFontsPath( episodeId ), MediaStorage.GetFileName( name ) );
    return File.Exists( path ) ? Results.File( path, "application/octet-stream" ) : Results.NotFound();
} ).RequireAuthorization();

app.MapGet( "/saveProgress", async ( HttpContext context, AnimeDbContext dbContext ) =>
{
    if( !int.TryParse( context.Request.Query["id"], out int episodeId ) )
    {
        return Results.BadRequest( "Invalid episode ID" );
    }

    string userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
    if( string.IsNullOrEmpty( userId ) )
    {
        return Results.Unauthorized();
    }

    var tsFromServer = context.Request.Query["timeSpan"].ToString();
    if( !double.TryParse( tsFromServer, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double seconds ) )
    {
        return Results.BadRequest( "Invalid timeSpan format" );
    }

    var timestamp = TimeSpan.FromSeconds(seconds);

    try
    {
        var progress = await dbContext.WatchProgresses
            .FirstOrDefaultAsync(wp => wp.UserId == userId && wp.EpisodeId == episodeId);

        if( progress == null )
        {
            progress = new WatchProgress
            {
                UserId = userId,
                EpisodeId = episodeId,
                Timestamp = timestamp
            };
            dbContext.WatchProgresses.Add( progress );
        }
        else
        {
            progress.Timestamp = timestamp;
        }

        // Délka dílu je pro všechny stejná, uložíme ji k dílu kvůli proužku v seznamu dílů
        if( double.TryParse( context.Request.Query["duration"], System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double duration )
            && duration > 0 && double.IsFinite( duration ) )
        {
            var episode = await dbContext.Episodes.FirstOrDefaultAsync( e => e.Id == episodeId );
            if( episode != null && ( episode.Duration == null || Math.Abs( episode.Duration.Value - duration ) > 1 ) )
            {
                episode.Duration = duration;
            }
        }

        await dbContext.SaveChangesAsync();
        return Results.Ok( "Progress saved successfully" );
    }
    catch( Exception )
    {
        // Log the exception
        return Results.Problem( "An error occurred while saving progress" );
    }
} );

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Anime}/{action=Index}/{id?}" );
app.MapRazorPages();

using( var scope = app.Services.CreateScope() )
{
    var services = scope.ServiceProvider;
    if( useSqlite )
    {
        await services.GetRequiredService<AnimeDbContext>().Database.MigrateAsync();
    }
    await DbInitializer.SeedRoles( services.GetRequiredService<RoleManager<IdentityRole>>() );
    await DbInitializer.SeedAdmin( services.GetRequiredService<UserManager<ApplicationUser>>(), app.Configuration, app.Logger );
}

app.Run();
