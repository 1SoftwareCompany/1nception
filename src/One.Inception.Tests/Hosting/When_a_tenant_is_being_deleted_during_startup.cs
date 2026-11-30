using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Machine.Specifications;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using One.Inception.MessageProcessing;
using One.Inception.Multitenancy;

namespace One.Inception.Hosting;

[Subject("Booter")]
public class When_a_tenant_is_being_deleted_during_startup
{
    Establish context = () =>
    {
        monitor = new TenantsOptionsMonitorMock("deleting", "starting_deletion", "healthy");
        monitor.CurrentValue.TenantsBeingDeleted = ["DELETING"];
        startup = new RecordingStartup(monitor);
        provider = BooterServices.With(monitor, startup).BuildServiceProvider();
        booter = new Booter(provider, monitor, NullLogger<Booter>.Instance);
    };

    Because of = () => booter.BootstrapInceptionAsync().GetAwaiter().GetResult();

    It should_skip_cluster_startup_for_the_tenant_already_being_deleted = () =>
        startup.ClusterStartupCalls.ShouldNotContain("deleting");

    It should_stop_bootstrapping_the_tenant_that_starts_deletion = () =>
        startup.ClusterStartupCalls.Count(tenant => tenant == "starting_deletion").ShouldEqual(1);

    It should_finish_cluster_startup_for_the_healthy_tenant = () =>
        startup.ClusterStartupCalls.Count(tenant => tenant == "healthy").ShouldEqual(ClusterNode.ClusterWideStartupsCount);

    It should_keep_the_deleting_tenant_resolvable_by_the_removal_handler = () =>
        provider.GetRequiredService<DefaultContextFactory>().Create("deleting", provider).IsTenantBeingDeleted.ShouldBeTrue();

    Cleanup after = () => provider.Dispose();

    static TenantsOptionsMonitorMock monitor;
    static RecordingStartup startup;
    static ServiceProvider provider;
    static Booter booter;

    class RecordingStartup(TenantsOptionsMonitorMock monitor) : IInceptionStartup, ITenantStartup
    {
        public ConcurrentBag<string> ClusterStartupCalls { get; } = new ConcurrentBag<string>();

        public Task BootstrapAsync() => Task.CompletedTask;

        public Task BootstrapAsync(IEnumerable<string> tenants)
        {
            string tenant = tenants.Single();
            ClusterStartupCalls.Add(tenant);

            if (tenant == "starting_deletion")
            {
                monitor.Change(new TenantsOptions
                {
                    Tenants = monitor.CurrentValue.Tenants,
                    TenantsBeingDeleted = ["DELETING", tenant]
                });
                throw new TenantBeingDeletedException(tenant);
            }

            return Task.CompletedTask;
        }
    }
}
