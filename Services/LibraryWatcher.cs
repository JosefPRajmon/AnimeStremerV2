using System.Threading.Channels;

namespace AnimePlayerV2.Services
{
    /// <summary>State of the library import shown to the administrator.</summary>
    public record LibraryProgress( bool Running, int Done = 0, int Total = 0, string? Series = null, int Added = 0, string? Error = null, DateTime? Finished = null );

    /// <summary>
    /// Runs library imports one at a time in the background: on request and periodically, to pick up new files.
    /// </summary>
    public class LibraryWatcher( IServiceScopeFactory scopes, MediaStorage storage, IConfiguration configuration, ILogger<LibraryWatcher> logger ) : BackgroundService
    {
        private record Request( string Folder, string[] Selected, string UserId );

        private readonly Channel<Request> _requests = Channel.CreateBounded<Request>( 1 );
        private volatile LibraryProgress _progress = new( false );
        private int _requested;

        public LibraryProgress Progress => Volatile.Read( ref _requested ) == 1 && !_progress.Running ? new LibraryProgress( true ) : _progress;

        /// <summary>Starts an import. Returns false when another one was already requested.</summary>
        public bool Start( string folder, IEnumerable<string> selected, string userId )
        {
            if( Interlocked.CompareExchange( ref _requested, 1, 0 ) != 0 )
            {
                return false;
            }
            return _requests.Writer.TryWrite( new Request( folder, selected.ToArray(), userId ) );
        }

        protected override async Task ExecuteAsync( CancellationToken stoppingToken )
        {
            if( storage.LibraryPath == null )
            {
                return;
            }

            double minutes = configuration.GetValue( "Library:ScanMinutes", 60.0 );
            TimeSpan interval = minutes > 0 ? TimeSpan.FromMinutes( minutes ) : Timeout.InfiniteTimeSpan;
            while( !stoppingToken.IsCancellationRequested )
            {
                Request? request = null;
                using( var timeout = CancellationTokenSource.CreateLinkedTokenSource( stoppingToken ) )
                {
                    timeout.CancelAfter( interval );
                    try
                    {
                        request = await _requests.Reader.ReadAsync( timeout.Token );
                    }
                    catch( OperationCanceledException ) when( !stoppingToken.IsCancellationRequested )
                    {
                        // Vypršel interval, následuje pravidelná kontrola nových dílů
                    }
                }
                await RunAsync( request, stoppingToken );
            }
        }

        private async Task RunAsync( Request? request, CancellationToken token )
        {
            LibraryProgress previous = _progress;
            _progress = new LibraryProgress( true );
            try
            {
                await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                var library = scope.ServiceProvider.GetRequiredService<LibraryService>();
                Action<LibraryProgress> report = progress => _progress = progress;
                int added = request == null
                    ? await library.ScanAsync( report, token )
                    : await library.SelectAsync( request.Folder, request.Selected, request.UserId, report, token );
                if( added > 0 )
                {
                    logger.LogInformation( "Library scan added {Count} episodes.", added );
                }
                _progress = request == null && added == 0 ? previous : _progress with { Running = false, Series = null, Added = added, Finished = DateTime.UtcNow };
            }
            catch( Exception ex ) when( !token.IsCancellationRequested )
            {
                logger.LogError( ex, "Library scan failed." );
                _progress = _progress with { Running = false, Error = "Import se nedokončil, podrobnosti jsou v protokolu kontejneru.", Finished = DateTime.UtcNow };
            }
            finally
            {
                if( request != null )
                {
                    Volatile.Write( ref _requested, 0 );
                }
            }
        }
    }
}
