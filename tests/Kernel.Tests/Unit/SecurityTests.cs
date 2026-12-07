using AlfacodeTeam.ServicePlatform.Exceptions;
using AlfacodeTeam.ServicePlatform.Pipelines.Actions;
using AlfacodeTeam.ServicePlatform.Security;
using AlfacodeTeam.ServicePlatform.Security.Contracts;
using KernelTests.Fixtures;
using KernelTests.Harness;

namespace KernelTests.Unit;

/// <summary>The pre-module gateway: ordering, fail-closed behaviour and identity flow.</summary>
public static class SecurityTests
{
    private const string Area = "Security: gateway and identity";

    public static void Register(TestRegistry r)
    {
        r.AddAsync(Area, "layers run in order and the first denial short-circuits the rest", async () =>
        {
            var ran = new List<string>();
            var gateway = new SecurityGateway(new ISecurityLayer[]
            {
                new DelegateLayer(_ =>
                {
                    ran.Add("first");
                    return new ValueTask<SecurityVerdict>(SecurityVerdict.Deny("refused", ActionStatus.Forbidden, "test.denied"));
                }),
                new DelegateLayer(_ =>
                {
                    ran.Add("second");
                    return new ValueTask<SecurityVerdict>(SecurityVerdict.Allow());
                }),
            });

            var verdict = await gateway.InspectAsync(ActionRequest.For("any.action"), CancellationToken.None);

            Assert.True(verdict.IsDenied);
            Assert.SequenceEqual(new[] { "first" }, ran, "a denial must stop the later layers from running");
        });

        r.AddAsync(Area, "an identity resolved by one layer is visible to the next layer", async () =>
        {
            var gateway = new SecurityGateway(new ISecurityLayer[]
            {
                new DelegateLayer(_ => new ValueTask<SecurityVerdict>(SecurityVerdict.AllowWith(Identity.AsUser("user-7")))),
                new DelegateLayer(request => new ValueTask<SecurityVerdict>(
                    request.Identity.UserId == "user-7"
                        ? SecurityVerdict.Allow()
                        : SecurityVerdict.Deny("the identity from the earlier layer was not visible"))),
            });

            var verdict = await gateway.InspectAsync(ActionRequest.For("any.action"), CancellationToken.None);

            Assert.True(verdict.IsAllowed, verdict.ToString());
            Assert.Equal<string?>("user-7", verdict.Identity?.UserId);
        });

        // A BROKEN LAYER IS AN EXCEPTION, NOT A DENIAL — and the distinction is
        // the fix for a leak this suite found. A denial's reason is published to
        // the caller as the user-facing message, so putting the layer's exception
        // text there put credential-store hosts and connection strings on the
        // user's screen; and nothing reported a denial, so a layer crashing on
        // every action looked like users mysteriously losing access.
        //
        // Raising instead routes it through the error pipeline: fixed public
        // sentence, full detail to the notifiers, and a status that says "server
        // fault" rather than "you do not have permission". It still fails closed,
        // which is what these two tests pin.
        r.AddAsync(Area, "a layer that throws fails closed, and raises rather than denying", async () =>
        {
            var gateway = new SecurityGateway(new ISecurityLayer[]
            {
                new DelegateLayer(_ => throw new InvalidOperationException("credential store offline")),
            });

            var failure = await Assert.ThrowsAsync<KernelException>(async () =>
                await gateway.InspectAsync(ActionRequest.For("any.action"), CancellationToken.None));

            Assert.Contains(failure.Message, nameof(DelegateLayer));
            Assert.Equal(ErrorSeverity.Critical, failure.Severity);
        });

        r.AddAsync(Area, "a layer that returns no verdict fails closed, and raises", async () =>
        {
            var gateway = new SecurityGateway(new ISecurityLayer[]
            {
                new DelegateLayer(_ => new ValueTask<SecurityVerdict>((SecurityVerdict)null!)),
            });

            var failure = await Assert.ThrowsAsync<KernelException>(async () =>
                await gateway.InspectAsync(ActionRequest.For("any.action"), CancellationToken.None));

            Assert.Contains(failure.Message, "returned no verdict");
        });

        // REGRESSION TESTS for a privilege escalation. The gateway used to finish by
        // reading the identity back OFF THE REQUEST and returning AllowWith(it). A
        // caller can put an identity on a request — DispatchAsync's third argument is
        // for exactly that — so an unauthenticated assertion came back out of the
        // gate countersigned, and OnDemandLoader binds it for every service to
        // resolve. Identity.AsAdmin() carries "*", so one line anywhere in the
        // process satisfied every HasPermission check in the application.
        //
        // The three tests below pin the whole rule: a layer is the only thing that
        // can resolve an identity; a gate with layers REPLACES rather than fills; and
        // a gate with no layers is explicitly not an authority and passes through.
        r.AddAsync(Area, "an identity the caller supplied is NOT endorsed by the gateway", async () =>
        {
            var gateway = new SecurityGateway(new ISecurityLayer[]
            {
                // A layer that permits the action but resolves nobody. The commonest
                // shape there is: a licence check, a kill switch, a maintenance gate.
                new DelegateLayer(_ => new ValueTask<SecurityVerdict>(SecurityVerdict.Allow())),
            });

            var request = ActionRequest.For("any.action", identity: Identity.AsAdmin());

            var verdict = await gateway.InspectAsync(request, CancellationToken.None);

            Assert.True(verdict.IsAllowed, verdict.ToString());
            Assert.Null(verdict.Identity);
        });

        r.AddAsync(Area, "a layer's verdict REPLACES a caller-supplied identity, it does not merely fill a gap", async () =>
        {
            var gateway = new SecurityGateway(new ISecurityLayer[]
            {
                new DelegateLayer(_ => new ValueTask<SecurityVerdict>(
                    SecurityVerdict.AllowWith(Identity.AsUser("user-7", permissions: new[] { "invoice:read" })))),
            });

            var verdict = await gateway.InspectAsync(
                ActionRequest.For("any.action", identity: Identity.AsAdmin()),
                CancellationToken.None);

            Assert.Equal<string?>("user-7", verdict.Identity?.UserId);
            Assert.False(verdict.Identity!.HasPermission("invoice:delete"),
                "the caller's admin assertion must not survive the layer's resolution");
        });

        r.Add(Area, "a gateway with layers is authoritative; one without layers is not", () =>
        {
            Assert.False(new SecurityGateway().IsAuthoritative);
            Assert.True(new SecurityGateway(new ISecurityLayer[]
            {
                new DelegateLayer(_ => new ValueTask<SecurityVerdict>(SecurityVerdict.Allow())),
            }).IsAuthoritative);
        });

        r.AddAsync(Area, "with no layers installed the action is allowed as a guest", async () =>
        {
            var verdict = await new SecurityGateway().InspectAsync(ActionRequest.For("any.action"), CancellationToken.None);

            Assert.True(verdict.IsAllowed);
            Assert.Null(verdict.Identity);
        });

        r.Add(Area, "Identity: the '*' permission satisfies any permission; a plain user does not", () =>
        {
            Assert.True(Identity.AsAdmin().HasPermission("invoice:delete"));
            Assert.False(Identity.AsUser("user-1", permissions: new[] { "invoice:read" }).HasPermission("invoice:delete"));
        });

        r.Add(Area, "Identity: a guest is not authenticated; a signed-in user is", () =>
        {
            Assert.True(Identity.Guest().IsGuest);
            Assert.False(Identity.Guest().IsAuthenticated);
            Assert.False(Identity.AsUser("user-1").IsGuest);
        });

        r.Add(Area, "SecurityVerdict.Deny refuses a success status", () =>
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => SecurityVerdict.Deny("refused", ActionStatus.Ok));
        });
    }
}
