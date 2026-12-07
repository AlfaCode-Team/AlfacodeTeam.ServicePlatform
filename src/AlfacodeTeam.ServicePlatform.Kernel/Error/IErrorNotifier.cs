using System.Threading;
using System.Threading.Tasks;

namespace AlfacodeTeam.ServicePlatform.Error;

/// <summary>
/// Somewhere a failure gets recorded or announced.
/// </summary>
/// <remarks>
/// <para>
/// A NOTIFIER MUST NOT THROW. It runs while the application is already handling a
/// failure. One that throws either replaces the original failure with its own — so
/// the cause is lost — or has to be wrapped by the pipeline, which is what
/// <see cref="ErrorPipeline"/> does precisely because this rule gets broken.
/// </para>
/// <para>
/// A NOTIFIER MUST NOT BE SLOW ON THE FAILING PATH. The user is waiting on a
/// failure response. Anything that reaches the network should queue the work and
/// return, not wait for a round trip — a notifier that blocks for a 30-second
/// connect timeout turns every error into a frozen window.
/// </para>
/// </remarks>
public interface IErrorNotifier
{
    /// <summary>
    /// The name used in the routing rules, e.g. <c>file</c>, <c>log</c>,
    /// <c>database</c>.
    /// </summary>
    string Name { get; }

    /// <summary>Record or announce the failure.</summary>
    Task NotifyAsync(ErrorContext context, CancellationToken cancellationToken);
}
