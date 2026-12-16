namespace AnimePlayerV2.Services
{
    /// <summary>Periodically imports new files from the chosen library folder.</summary>
    public class LibraryWatcher( IServiceScopeFactory scopes, MediaStorage storage, IConfiguration configuration, ILogger<LibraryWatcher> logger ) : BackgroundService
    {
        protected override async Task ExecuteAsync( CancellationToken stoppingToken )
        {
            double minutes = configuration.GetValue( "Library:ScanMinutes", 60.0 );
            if( storage.LibraryPath == null || minutes <= 0 )
            {
                return;
            }

            using var timer = new PeriodicTimer( TimeSpan.FromMinutes( minutes ) );
            while( await timer.WaitForNextTickAsync( stoppingToken ) )
            {
                try
                {
                    await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                    int count = await scope.ServiceProvider.GetRequiredService<LibraryService>().ScanAsync();
                    if( count > 0 )
                    {
                        logger.LogInformation( "Library scan added {Count} episodes.", count );
                    }
                }
                catch( Exception ex ) when( ex is not OperationCanceledException )
                {
                    logger.LogError( ex, "Library scan failed." );
                }
            }
        }
    }
}
