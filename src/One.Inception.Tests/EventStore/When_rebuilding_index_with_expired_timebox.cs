using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Machine.Specifications;
using One.Inception.Cluster.Job;
using One.Inception.EventStore.Index;
using One.Inception.EventStore.Index.Handlers;
using One.Inception.Projections.Versioning;

namespace One.Inception.EventStore;

[Subject(typeof(EventStoreIndexBuilder))]
public class When_rebuilding_index_with_expired_timebox
{
    static RecordingCommandPublisher commandPublisher;
    static RecordingTimeoutPublisher timeoutPublisher;
    static FakeJobRunner jobRunner;
    static EventStoreIndexBuilder builder;
    static EventStoreIndexManagerId indexId;

    Establish context = () =>
    {
        commandPublisher = new RecordingCommandPublisher();
        timeoutPublisher = new RecordingTimeoutPublisher();
        jobRunner = new FakeJobRunner();
        indexId = new EventStoreIndexManagerId(typeof(EventToAggregateRootId).GetContractId(), "uncgavtest4");
        builder = new EventStoreIndexBuilder(
            commandPublisher,
            timeoutPublisher,
            jobRunner,
            new FakeEventToAggregateRootIdJobFactory(),
            null);
    };

    class And_job_is_running_within_timebox
    {
        Establish context = () => jobRunner.StatusToReturn = JobExecutionStatus.Running;

        Because of = () =>
        {
            var timebox = new VersionRequestTimebox(DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(10));
            var request = new EventStoreIndexRequested(indexId, DateTimeOffset.UtcNow, timebox, 2);
            builder.HandleAsync(new RebuildIndexInternal(request, DateTime.UtcNow, 2), CancellationToken.None).GetAwaiter().GetResult();
        };

        It should_reschedule_rebuild = () => timeoutPublisher.Published.Count.ShouldEqual(1);
        It should_not_publish_finalize = () => commandPublisher.Published.ShouldBeEmpty();
    }

    class And_job_is_running_after_timebox_expired
    {
        Establish context = () => jobRunner.StatusToReturn = JobExecutionStatus.Running;

        Because of = () =>
        {
            var timebox = new VersionRequestTimebox(DateTime.UtcNow.AddMinutes(-10), DateTime.UtcNow.AddMinutes(-1));
            var request = new EventStoreIndexRequested(indexId, DateTimeOffset.UtcNow, timebox, 2);
            builder.HandleAsync(new RebuildIndexInternal(request, DateTime.UtcNow, 2), CancellationToken.None).GetAwaiter().GetResult();
        };

        It should_stop_rescheduling = () => timeoutPublisher.Published.ShouldBeEmpty();
        It should_not_publish_finalize = () => commandPublisher.Published.ShouldBeEmpty();
    }

    class And_job_completes
    {
        Establish context = () => jobRunner.StatusToReturn = JobExecutionStatus.Completed;

        Because of = () =>
        {
            var timebox = new VersionRequestTimebox(DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(10));
            var request = new EventStoreIndexRequested(indexId, DateTimeOffset.UtcNow, timebox, 2);
            builder.HandleAsync(new RebuildIndexInternal(request, DateTime.UtcNow, 2), CancellationToken.None).GetAwaiter().GetResult();
        };

        It should_publish_finalize_command = () => commandPublisher.Published.Count.ShouldEqual(1);
        It should_not_reschedule = () => timeoutPublisher.Published.ShouldBeEmpty();
    }

    sealed class FakeJobRunner : IInceptionJobRunner
    {
        public JobManager JobManager => null;
        public JobExecutionStatus StatusToReturn { get; set; } = JobExecutionStatus.Completed;
        public Task<JobExecutionStatus> ExecuteAsync(IInceptionJob<object> job, CancellationToken cancellationToken = default)
            => Task.FromResult(StatusToReturn);
        public void Dispose() { }
    }

    sealed class FakeEventToAggregateRootIdJobFactory : IRebuildIndex_EventToAggregateRootId_JobFactory
    {
        public string GetJobName() => "fake-index-job";
        public IInceptionJob<object> CreateJob(VersionRequestTimebox timebox, int maxDegreeOfParallelism) => null;
    }

    sealed class RecordingCommandPublisher : IPublisher<ICommand>
    {
        public List<ICommand> Published { get; } = [];
        public Task<bool> PublishAsync(ICommand message, Dictionary<string, string> messageHeaders)
        {
            Published.Add(message);
            return Task.FromResult(true);
        }
        public Task<bool> PublishAsync(ICommand message, DateTimeOffset publishAt, Dictionary<string, string> messageHeaders = null)
            => PublishAsync(message, messageHeaders);
        public Task<bool> PublishAsync(ICommand message, TimeSpan publishAfter, Dictionary<string, string> messageHeaders = null)
            => PublishAsync(message, messageHeaders);
        public Task<bool> PublishAsync(byte[] messageRaw, Type messageType, string tenant, Dictionary<string, string> messageHeaders = null)
            => Task.FromResult(true);
    }

    sealed class RecordingTimeoutPublisher : IPublisher<IScheduledMessage>
    {
        public List<IScheduledMessage> Published { get; } = [];
        public Task<bool> PublishAsync(IScheduledMessage message, Dictionary<string, string> messageHeaders)
        {
            Published.Add(message);
            return Task.FromResult(true);
        }
        public Task<bool> PublishAsync(IScheduledMessage message, DateTimeOffset publishAt, Dictionary<string, string> messageHeaders = null)
            => PublishAsync(message, messageHeaders);
        public Task<bool> PublishAsync(IScheduledMessage message, TimeSpan publishAfter, Dictionary<string, string> messageHeaders = null)
            => PublishAsync(message, messageHeaders);
        public Task<bool> PublishAsync(byte[] messageRaw, Type messageType, string tenant, Dictionary<string, string> messageHeaders = null)
            => Task.FromResult(true);
    }
}
