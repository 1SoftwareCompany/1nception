using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using One.Inception.Cluster.Job;
using One.Inception.EventStore.Index.Handlers;
using One.Inception.EventStore.Players;
using One.Inception.Multitenancy;
using One.Inception.Projections.Rebuilding;
using One.Inception.Workflow;
using System;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace One.Inception.Projections.Versioning;

[DataContract(Name = "d0dc548e-cbb1-4cb8-861b-e5f6bef68116")]
public sealed class ProjectionBuilder : ProcessManager, ISystemProcessManager,
    IEventHandle<ProjectionVersionRequested>,
    IEventHandle<ProjectionVersionRequestPaused>,
    IProcessManagerTimeoutHandle<CreateNewProjectionVersion>,
    IProcessManagerTimeoutHandle<ProjectionVersionRequestHeartbeat>
{
    private static readonly Action<ILogger, JobExecutionStatus, Exception> LogProjectionReplayStatus = LoggerMessage.Define<JobExecutionStatus>(LogLevel.Debug, InceptionLogEvent.ProjectionWrite, "Replay projection version {@inception_projection_rebuild}.");

    private ILogger logger;

    private TenantsOptions tenants;
    private readonly IInceptionJobRunner jobRunner;
    private readonly RebuildProjection_JobFactory fastJobFactory;
    private readonly RebuildProjectionSequentially_JobFactory sequentialJobFactory;
    private readonly ReplayNotPersistedProjection_Job_JobFactory replayNotPersistedProjection_Job;

    public ProjectionBuilder(IPublisher<ICommand> commandPublisher, IPublisher<IScheduledMessage> timeoutRequestPublisher, IOptionsMonitor<TenantsOptions> monitor, IInceptionJobRunner jobRunner, RebuildProjection_JobFactory fastJobFactory, RebuildProjectionSequentially_JobFactory sequentialJobFactory, ILogger<ProjectionBuilder> logger, ReplayNotPersistedProjection_Job_JobFactory replayNotPersistedProjection_Job)
        : base(commandPublisher, timeoutRequestPublisher)
    {
        this.tenants = monitor.CurrentValue;
        this.jobRunner = jobRunner;
        this.fastJobFactory = fastJobFactory;
        this.sequentialJobFactory = sequentialJobFactory;
        this.replayNotPersistedProjection_Job = replayNotPersistedProjection_Job;
        this.logger = logger;

        monitor.OnChange(OptionsForTenantReloaded);
    }

    public Task HandleAsync(ProjectionVersionRequested @event, CancellationToken cancellationToken)
    {
        var startRebuildAt = @event.Timebox.RequestStartAt;
        if (startRebuildAt.AddMinutes(5) > DateTime.UtcNow && @event.Timebox.HasExpired == false)
        {
            return RequestTimeoutAsync(new CreateNewProjectionVersion(@event, @event.Timebox.RequestStartAt));
            //RequestTimeout(new ProjectionVersionRequestHeartbeat(@event, @event.Timebox.FinishRequestUntil));
        }

        return Task.CompletedTask;
    }

    public Task HandleAsync(ProjectionVersionRequestPaused @event, CancellationToken cancellationToken)
    {
        var job = GetJob(@event.Version, new ReplayEventsOptions(), new VersionRequestTimebox(@event.Timestamp.DateTime));

        return jobRunner.JobManager.CancelAsync(job.Name);
    }

    private IInceptionJob<object> GetJob(ProjectionVersion version, ReplayEventsOptions replayEventsOptions, VersionRequestTimebox requestTimebox)
    {
        IProjection_JobFactory factory;
        var projectionType = version.ProjectionName.GetTypeByContract();

        bool isUnorderedProjection = projectionType.IsProjectionReplayOrdered() == false;
        bool isPeristsedProjection = projectionType.IsPersistedProjection();

        if (isPeristsedProjection && isUnorderedProjection)
            factory = fastJobFactory;
        else if (isPeristsedProjection && isUnorderedProjection == false)
            factory = sequentialJobFactory;
        else
            factory = replayNotPersistedProjection_Job;

        IInceptionJob<object> job = factory.CreateJob(version, replayEventsOptions, requestTimebox);

        return job;
    }

    public async Task HandleAsync(CreateNewProjectionVersion processManagersTimeout, CancellationToken cancellationToken)
    {
        if (tenants.Tenants.Contains(processManagersTimeout.Tenant) == false)
        {
            logger.LogWarning("Tenant is not present in the tenants configuration, and the projection won't be rebuilt.");
            return;
        }

        IInceptionJob<object> job = GetJob(processManagersTimeout.ProjectionVersionRequest.Version, processManagersTimeout.ProjectionVersionRequest.ReplayEventsOptions, processManagersTimeout.ProjectionVersionRequest.Timebox);
        JobExecutionStatus result = await jobRunner.ExecuteAsync(job, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        LogProjectionReplayStatus(logger, result, null);

        if (result == JobExecutionStatus.Running)
        {
            DateTime rescheduleFor = DateTime.UtcNow.AddSeconds(31);
            if (processManagersTimeout.ProjectionVersionRequest.Version.ProjectionName == EventStoreIndexStatus.ContractId
                || processManagersTimeout.ProjectionVersionRequest.Version.ProjectionName == ProjectionVersionsHandler.ContractId)
            {
                // The EventStoreIndexStatus and ProjectionVersionsHandler are special projections that are used to track the state of the event store index.
                // Therefore, we need to reschedule the timeout for these projections to be sooner than the default 31 seconds.
                rescheduleFor = DateTime.UtcNow;
            }

            await RequestTimeoutAsync(new CreateNewProjectionVersion(processManagersTimeout.ProjectionVersionRequest, rescheduleFor));
        }
        else if (result == JobExecutionStatus.Failed)
        {
            var cancel = new CancelProjectionVersionRequest(processManagersTimeout.ProjectionVersionRequest.Id, processManagersTimeout.ProjectionVersionRequest.Version, "Failed");
            await commandPublisher.PublishAsync(cancel);
        }
        else if (result == JobExecutionStatus.Completed)
        {
            var finalize = new FinalizeProjectionVersionRequest(processManagersTimeout.ProjectionVersionRequest.Id, processManagersTimeout.ProjectionVersionRequest.Version);
            await commandPublisher.PublishAsync(finalize);
        }
    }

    public Task HandleAsync(ProjectionVersionRequestHeartbeat processManagerTimeout, CancellationToken cancellationToken)
    {
        var timedout = new TimeoutProjectionVersionRequest(processManagerTimeout.ProjectionVersionRequest.Id, processManagerTimeout.ProjectionVersionRequest.Version, processManagerTimeout.ProjectionVersionRequest.Timebox);

        return commandPublisher.PublishAsync(timedout);
    }

    private void OptionsForTenantReloaded(TenantsOptions newOptions)
    {
        if (tenants.Tenants.SequenceEqual(newOptions.Tenants) == false)
        {
            if (logger.IsEnabled(LogLevel.Debug))
                logger.LogDebug("Cronus tenants options re-loaded with {@options}", newOptions);

            tenants = newOptions;
        }
    }
}

[DataContract(Name = "029602fa-db90-47a4-9c8b-c304d5ee177a")]
public sealed class CreateNewProjectionVersion : ISystemScheduledMessage
{
    CreateNewProjectionVersion()
    {
        Timestamp = DateTimeOffset.UtcNow;
    }

    public CreateNewProjectionVersion(ProjectionVersionRequested projectionVersionRequest, DateTime publishAt) : this()
    {
        ProjectionVersionRequest = projectionVersionRequest;
        PublishAt = publishAt;
    }

    [DataMember(Order = 1)]
    public ProjectionVersionRequested ProjectionVersionRequest { get; private set; }

    [DataMember(Order = 2)]
    public DateTimeOffset PublishAt { get; set; }

    [DataMember(Order = 3)]
    public DateTimeOffset Timestamp { get; private set; }

    public string Tenant { get { return ProjectionVersionRequest.Id.Tenant; } }
}

[DataContract(Name = "11c1ae7d-04f4-4266-a21e-78ddc440d68b")]
public sealed class ProjectionVersionRequestHeartbeat : ISystemScheduledMessage
{
    ProjectionVersionRequestHeartbeat()
    {
        Timestamp = DateTimeOffset.UtcNow;
    }

    public ProjectionVersionRequestHeartbeat(ProjectionVersionRequested projectionVersionRequest, DateTime publishAt) : this()
    {
        ProjectionVersionRequest = projectionVersionRequest;
        PublishAt = publishAt;
    }

    [DataMember(Order = 1)]
    public ProjectionVersionRequested ProjectionVersionRequest { get; private set; }

    [DataMember(Order = 2)]
    public DateTimeOffset PublishAt { get; set; }

    [DataMember(Order = 2)]
    public DateTimeOffset Timestamp { get; private set; }

    public string Tenant { get { return ProjectionVersionRequest.Id.Tenant; } }
}
