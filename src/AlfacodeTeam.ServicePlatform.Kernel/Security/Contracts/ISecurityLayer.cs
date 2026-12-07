using System.Threading;
using System.Threading.Tasks;
using AlfacodeTeam.ServicePlatform.Container;
using AlfacodeTeam.ServicePlatform.Pipelines.Actions;

namespace AlfacodeTeam.ServicePlatform.Security.Contracts;

/// <summary>
/// One check in the security gateway, which runs BEFORE any module is loaded.
/// </summary>
/// <remarks>
/// <para>
/// NEVER THROW. Return a <see cref="SecurityVerdict"/>, always — including when
/// the layer's own dependency is unavailable. A layer that throws turns a refusal
/// and a bug into the same event, and whichever <c>catch</c> handles both ends up
/// deciding security policy by accident.
/// </para>
/// <para>
/// FAIL OPEN OR FAIL CLOSED — DECIDE, AND SAY SO. The two are both defensible and
/// the choice belongs to the layer, in a comment. An application firewall should
/// fail OPEN: a firewall whose cache outage takes the application down has become
/// the attack. An authentication layer should fail CLOSED: if it cannot tell who
/// you are, it does not know that you may proceed.
/// </para>
/// <para>
/// ORDER IS CHEAPEST FIRST. Layers run in the order they are registered and the
/// first denial short-circuits, so a refused action costs only the checks before
/// the one that refused it, and never a module.
/// </para>
/// <para>
/// ASYNC, UNLIKE THE PHP ORIGINAL. The PHP layer contract is synchronous because
/// its checks are regex passes and string compares. A desktop layer may have to
/// read a credential from the OS keychain, check a certificate, or refresh an
/// expired token — real I/O. Making this synchronous would mean either blocking a
/// UI thread inside the gateway or wrapping it in <c>.Result</c>, which is the
/// classic way to deadlock a desktop application.
/// </para>
/// </remarks>
public interface ISecurityLayer
{
    /// <summary>
    /// Inspect the action. Return a verdict; never throw.
    /// </summary>
    ValueTask<SecurityVerdict> CheckAsync(ActionRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// A security layer that needs ports — a cache, a logger, a clock.
/// </summary>
/// <remarks>
/// <para>
/// Layers are constructed in the application's bootstrap, BEFORE the container
/// exists, so a layer cannot take its ports through its constructor. The kernel
/// calls <see cref="UsePorts"/> during materialization, handing over the SAME
/// adapters every module resolves.
/// </para>
/// <para>
/// That sameness is the point. Without it a layer has to construct its own
/// adapter, and then the application has two cache clients, two log destinations
/// and two sets of connection limits — with the one inside the security gateway
/// being the one nobody remembers to configure.
/// </para>
/// <para>
/// An explicitly-supplied dependency should WIN over what arrives here, so a test
/// can pass a fake without needing a container at all.
/// </para>
/// </remarks>
public interface IPortAwareLayer
{
    /// <summary>
    /// Receive the application-lifetime ports. Called once, during
    /// materialization, before the first action runs.
    /// </summary>
    /// <param name="ports">
    /// Read-only access to the core container. It is an <see cref="IResolver"/>
    /// rather than the container itself so a layer cannot register into the
    /// application-lifetime container from here.
    /// </param>
    void UsePorts(IResolver ports);
}
