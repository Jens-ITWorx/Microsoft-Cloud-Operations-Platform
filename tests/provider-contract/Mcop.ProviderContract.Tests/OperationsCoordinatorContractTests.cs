using Mcop.Application;
using Mcop.Domain;
using Mcop.Infrastructure;

namespace Mcop.ProviderContract.Tests;

public sealed class OperationsCoordinatorContractTests
{
    [Fact]
    public void Coordinator_HasNoDirectProviderOrTokenDependency()
    {
        var dependencies = typeof(OperationsPlatformService)
            .GetConstructors()
            .Single()
            .GetParameters()
            .Select(parameter => parameter.ParameterType)
            .ToArray();

        Assert.DoesNotContain(typeof(IProviderAdapter), dependencies);
        Assert.DoesNotContain(typeof(IGraphTokenProvider), dependencies);
        Assert.DoesNotContain(typeof(IExchangeTokenProvider), dependencies);
        Assert.DoesNotContain(typeof(IAzureTokenProvider), dependencies);
        Assert.Contains(typeof(ActionDispatchService), dependencies);
        Assert.Contains(typeof(M7WorkflowService), dependencies);
        Assert.Contains(typeof(M8GovernanceService), dependencies);
    }

    [Fact]
    public void DurableOperationsModels_HaveNoSecretOrTokenFields()
    {
        var modelTypes = new[]
        {
            typeof(OperationalSchedule),
            typeof(ScheduleOccurrence),
            typeof(ApprovalRequest),
            typeof(OperationalTask),
            typeof(OperationalNotification),
            typeof(LifecyclePolicy),
            typeof(LifecycleRun)
        };
        var forbidden = new[] { "token", "secret", "credential", "password" };
        foreach (var property in modelTypes.SelectMany(type => type.GetProperties()))
        {
            Assert.DoesNotContain(
                forbidden,
                value => property.Name.Contains(value, StringComparison.OrdinalIgnoreCase));
        }
    }
}
