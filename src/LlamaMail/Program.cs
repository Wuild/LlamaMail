using Avalonia;
using Avalonia.Threading;
using System.IO.Pipes;
using Velopack;

namespace LlamaMail;

internal static class Program
{
#if DEBUG
    // Keep an installed/release copy from swallowing Rider debug launches.
    private const string InstanceMutexName = "LlamaMail.Debug.SingleInstance.v1";
    private const string ActivationPipeName = "LlamaMail.Debug.Activate.v1";
#else
    private const string InstanceMutexName = "LlamaMail.SingleInstance.v1";
    private const string ActivationPipeName = "LlamaMail.Activate.v1";
#endif
    private static Mutex? _instanceMutex;
    private static CancellationTokenSource? _activationCancellation;
    private static Task? _activationTask;

    [STAThread]
    public static void Main(string[] args)
    {
        VelopackApp.Build().Run();

        _instanceMutex = new Mutex(initiallyOwned: true, InstanceMutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            SignalExistingInstance();
            _instanceMutex.Dispose();
            return;
        }

        _activationCancellation = new CancellationTokenSource();
        _activationTask = ListenForActivationAsync(
            _activationCancellation.Token);

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            _activationCancellation.Cancel();
            try
            {
                _activationTask.Wait(TimeSpan.FromSeconds(1));
            }
            catch (AggregateException exception)
                when (exception.InnerExceptions.All(inner =>
                    inner is OperationCanceledException))
            {
                // Normal application shutdown.
            }
            _activationCancellation.Dispose();
            _instanceMutex.ReleaseMutex();
            _instanceMutex.Dispose();
        }
    }

    private static void SignalExistingInstance()
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                using var activation = new NamedPipeClientStream(
                    ".",
                    ActivationPipeName,
                    PipeDirection.Out,
                    PipeOptions.Asynchronous);
                activation.Connect(100);
                activation.WriteByte(1);
                return;
            }
            catch (Exception exception) when (
                exception is IOException or TimeoutException)
            {
                Thread.Sleep(50);
            }
        }
    }

    private static async Task ListenForActivationAsync(
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await using var activation = new NamedPipeServerStream(
                ActivationPipeName,
                PipeDirection.In,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);
            await activation.WaitForConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            _ = activation.ReadByte();
            Dispatcher.UIThread.Post(() =>
            {
                if (Application.Current is App app)
                    app.ActivateMainWindow();
            });
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
