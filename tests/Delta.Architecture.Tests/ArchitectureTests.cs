using System.Reflection;
using Delta.BatchProcessor.Controllers;
using Delta.BatchProcessor.Domain;
using Delta.BatchProcessor.Services;
using Delta.Cache;
using Delta.Common.Domain;
using Delta.EdgeGateway.Clients;
using Delta.EdgeGateway.Controllers;
using Delta.EdgeGateway.RateLimiting;
using Delta.IngestionService.Clients;
using Delta.IngestionService.Controllers;
using Delta.IngestionService.UseCases;
using Delta.LedgerService.Controllers;
using Delta.LedgerService.Services;
using Delta.Outbox;
using Delta.QueryService.Adapters;
using Delta.QueryService.Controllers;
using Delta.QueryService.Services;
using Delta.RiskEngine.Controllers;
using Delta.RiskEngine.Services;
using Delta.StreamProcessor.Processing;
using Delta.StreamProcessor.Sinks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;

namespace Delta.Architecture.Tests;

public sealed class ArchitectureTests
{
    public static readonly TheoryData<Type> BusinessControllers =
    [
        typeof(EdgeGatewayController),
        typeof(IngestionController),
        typeof(RiskEvaluationController),
        typeof(LedgerController),
        typeof(AnalyticsQueryController),
        typeof(BatchJobController)
    ];

    public static readonly TheoryData<Type> DomainContracts =
    [
        typeof(RequestContext),
        typeof(TransactionCommand),
        typeof(RiskEvaluationRequest),
        typeof(RiskDecision),
        typeof(RiskDecision.Approved),
        typeof(RiskDecision.Rejected),
        typeof(RiskDecision.ManualReviewRequired),
        typeof(TransactionReceipt),
        typeof(LedgerEntryDto),
        typeof(ValidatedTransactionEvent),
        typeof(AnalyticsSummaryDto),
        typeof(BatchJobLaunchRequest),
        typeof(BulkTransactionItem),
        typeof(TenantSettlementSummaryDto),
        typeof(BatchJobExecutionDto)
    ];

    [Theory]
    [MemberData(nameof(BusinessControllers))]
    public void Controllers_AreClassicApiControllersWithAttributeRoutes(Type controller)
    {
        Assert.True(typeof(ControllerBase).IsAssignableFrom(controller), $"{controller.Name} must derive from ControllerBase.");
        Assert.NotNull(controller.GetCustomAttribute<ApiControllerAttribute>());
        Assert.NotNull(controller.GetCustomAttribute<RouteAttribute>());

        var hasHttpMethod = controller.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .SelectMany(method => method.GetCustomAttributes<HttpMethodAttribute>(inherit: true))
            .Any();
        Assert.True(hasHttpMethod, $"{controller.Name} must declare classic [HttpGet]/[HttpPost] action methods.");
    }

    [Theory]
    [MemberData(nameof(BusinessControllers))]
    public void Controllers_DoNotInjectDbContextsOrRepositories(Type controller)
    {
        var fields = controller.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        foreach (var field in fields)
        {
            var fieldType = field.FieldType;
            Assert.False(
                fieldType.Namespace?.Contains("EntityFrameworkCore", StringComparison.Ordinal) == true,
                $"{controller.Name}.{field.Name} must not inject an EF Core context/repository directly.");
        }
    }

    [Theory]
    [MemberData(nameof(DomainContracts))]
    public void DomainContracts_AreImmutableRecordsAndPureDomainAssembly(Type contract)
    {
        var isRecord = contract.GetProperty("EqualityContract", BindingFlags.Instance | BindingFlags.NonPublic) is not null;
        Assert.True(
            isRecord || contract.IsSealed,
            $"{contract.Name} must be an immutable record or sealed type.");
        Assert.Equal("Delta.Common.Domain", contract.Assembly.GetName().Name);

        var referencedAssemblies = contract.Assembly.GetReferencedAssemblies().Select(a => a.Name).ToList();
        Assert.DoesNotContain(referencedAssemblies, name => name is not null && name.Contains("EntityFrameworkCore", StringComparison.Ordinal));
        Assert.DoesNotContain(referencedAssemblies, name => name is not null && name.StartsWith("Delta.", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(BusinessControllers))]
    public void Controllers_ResideInServiceControllerNamespaces(Type controller)
    {
        Assert.EndsWith(".Controllers", controller.Namespace, StringComparison.Ordinal);
    }

    [Fact]
    public void Services_DoNotReferenceOtherServiceAssembliesDirectly()
    {
        var serviceAssemblies = new[]
        {
            typeof(EdgeGatewayController).Assembly,
            typeof(IngestionController).Assembly,
            typeof(RiskEvaluationController).Assembly,
            typeof(LedgerController).Assembly,
            typeof(PolyglotAnalyticsSink).Assembly,
            typeof(AnalyticsQueryController).Assembly,
            typeof(BatchJobController).Assembly
        };

        foreach (var assembly in serviceAssemblies)
        {
            var self = assembly.GetName().Name;
            var referenced = assembly.GetReferencedAssemblies()
                .Select(name => name.Name)
                .Where(name => name is not null && name.StartsWith("Delta.", StringComparison.Ordinal));

            foreach (var reference in referenced)
            {
                var isCrossServiceReference = serviceAssemblies.Any(candidate =>
                    candidate.GetName().Name == reference && reference != self);

                Assert.False(
                    isCrossServiceReference,
                    $"{self} must not reference another service assembly directly ({reference}); use HTTP contracts or shared libs.");
            }
        }
    }

    [Fact]
    public void SharedLibraries_DoNotReferenceServiceAssemblies()
    {
        var sharedAssemblies = new[]
        {
            typeof(RequestContext).Assembly,
            typeof(OutboxEventEntity).Assembly,
            typeof(TwoTierNearCache).Assembly
        };
        var serviceTypes = new[]
        {
            typeof(EdgeGatewayController), typeof(IngestionController), typeof(RiskEvaluationController),
            typeof(LedgerController), typeof(AnalyticsQueryController), typeof(BatchJobController)
        };
        var serviceAssemblyNames = serviceTypes.Select(type => type.Assembly.GetName().Name).ToHashSet();

        foreach (var assembly in sharedAssemblies)
        {
            var references = assembly.GetReferencedAssemblies().Select(name => name.Name);
            Assert.DoesNotContain(references, name => name is not null && serviceAssemblyNames.Contains(name));
        }
    }

    [Fact]
    public void IngestionPorts_UseInterfacesNotConcreteHttpClients()
    {
        var useCaseConstructor = typeof(IngestionOrchestrationUseCase).GetConstructors().Single();
        var parameterTypes = useCaseConstructor.GetParameters().Select(p => p.ParameterType).ToList();

        Assert.Contains(typeof(IIdempotencyService), parameterTypes);
        Assert.Contains(typeof(IRiskEngineClient), parameterTypes);
        Assert.Contains(typeof(ILedgerServiceClient), parameterTypes);
        Assert.DoesNotContain(typeof(HttpRiskEngineClient), parameterTypes);
        Assert.DoesNotContain(typeof(HttpLedgerServiceClient), parameterTypes);
    }

    [Fact]
    public void EdgeGateway_ControllerDependsOnAbstractionsOnly()
    {
        var fields = typeof(EdgeGatewayController)
            .GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
            .Select(field => field.FieldType)
            .ToList();

        Assert.Contains(typeof(IIngestionGatewayClient), fields);
        Assert.Contains(typeof(IQueryGatewayClient), fields);
        Assert.Contains(typeof(IBatchGatewayClient), fields);
        Assert.Contains(typeof(TenantTokenBucketRateLimiter), fields);
    }

    [Fact]
    public void BatchController_UsesOrchestrationServiceOnly()
    {
        var fields = typeof(BatchJobController)
            .GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
            .Select(field => field.FieldType)
            .ToList();

        Assert.Equal([typeof(BatchJobOrchestrationService)], fields);
    }

    [Fact]
    public void ProductionAssemblies_DoNotDeclareFieldInjectedServices()
    {
        var serviceTypes = new[]
        {
            typeof(EdgeGatewayController), typeof(IngestionController), typeof(RiskEvaluationController),
            typeof(LedgerController), typeof(AnalyticsQueryController), typeof(BatchJobController),
            typeof(IngestionOrchestrationUseCase), typeof(LedgerCommandService), typeof(ParallelRiskEvaluationService),
            typeof(PolyglotAnalyticsSink), typeof(AnalyticsQueryService), typeof(BatchJobOrchestrationService)
        };

        foreach (var type in serviceTypes)
        {
            var constructorFields = type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                .Where(field => !field.IsInitOnly)
                .Where(field => field.FieldType.Assembly.GetName().Name?.StartsWith("Delta.", StringComparison.Ordinal) == true
                    || field.FieldType.Namespace?.StartsWith("Microsoft", StringComparison.Ordinal) == true)
                .ToList();

            Assert.True(constructorFields.Count == 0, $"Type {type.Name} has mutable service fields: {string.Join(", ", constructorFields.Select(f => f.Name))}");
        }
    }
}
