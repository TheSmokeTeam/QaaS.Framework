using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using QaaS.Framework.Providers.ObjectCreation;
using QaaS.Framework.Providers.Providers;
using QaaS.Framework.SDK.ContextObjects;
using QaaS.Framework.SDK.Hooks;
using QaaS.Framework.SDK.Session.SessionDataObjects;
using QaaS.Framework.SDK.Session.SessionDataObjects.RunningSessionsObjects;

namespace QaaS.Framework.Providers.Tests;

[TestFixture]
public class AssemblyDiscoveryTests
{
    [Test]
    public void GetImplementationCandidates_PreservesOrderAndOmitsUnrelatedAssemblies()
    {
        var provider = typeof(ByNameObjectCreator).Assembly;
        var contract = typeof(IHook).Assembly;
        var entry = GetType().Assembly;
        var candidates = ByNameObjectCreator.GetImplementationCandidates(
            typeof(IHook), [entry, typeof(object).Assembly, contract, provider, entry]);

        Assert.That(candidates, Is.EqualTo(new[] { entry, contract, provider, entry }));
    }

    [Test]
    public void GetImplementationCandidates_KeepsAssembliesWithMissingReferences()
    {
        // The SDK has dependencies outside this snapshot. A missing reference
        // could supply a base class or a type forwarder.
        var candidates = ByNameObjectCreator.GetImplementationCandidates(
            typeof(AssemblyDiscoveryTests.NestedContract), [typeof(IHook).Assembly]);

        Assert.That(candidates, Is.EqualTo(new[] { typeof(IHook).Assembly }));
    }

    [Test]
    public void GetImplementationCandidates_KeepsDynamicAndCustomAssemblies()
    {
        var dynamicAssembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("DynamicDiscovery"), AssemblyBuilderAccess.RunAndCollect);
        var custom = new Mock<Assembly>(MockBehavior.Strict);
        Assembly[] candidates = [dynamicAssembly, custom.Object];

        Assert.That(ByNameObjectCreator.GetImplementationCandidates(typeof(IHook), candidates),
            Is.EqualTo(candidates));
        custom.VerifyNoOtherCalls();
    }

    [Test]
    public void GetImplementationCandidates_KeepsAssembliesFromAnotherLoadContext()
    {
        var context = new AssemblyLoadContext("local plugin", isCollectible: true);
        try
        {
            var plugin = context.LoadFromAssemblyPath(typeof(IHook).Assembly.Location);
            Assert.That(ByNameObjectCreator.GetImplementationCandidates(typeof(NestedContract), [plugin]),
                Is.EqualTo(new[] { plugin }));
        }
        finally
        {
            context.Unload();
        }
    }

    [Test]
    public void HookProvider_CustomPredicateStillSeesUnrelatedTypes()
    {
        var context = new Context
        {
            Logger = NullLogger.Instance,
            RootConfiguration = new ConfigurationBuilder().Build(),
            CurrentRunningSessions = new RunningSessions(new Dictionary<string, RunningSessionData<object, object>>())
        };
        var creator = new Mock<IByNameObjectCreator>();
        creator.Setup(c => c.IsTypeSubClassOfT<IHook>(typeof(object))).Returns(false);
        var provider = new HookProvider<IHook>(context, creator.Object);
        typeof(HookProvider<IHook>).GetField("_hookAssemblies", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(provider, new[] { typeof(object).Assembly });

        var error = Assert.Throws<ArgumentException>(() => provider.GetSupportedInstanceByName("Unknown"));
        Assert.That(error!.Message, Does.Contain(typeof(object).Assembly.FullName));
        creator.Verify(c => c.IsTypeSubClassOfT<IHook>(typeof(object)), Times.Once);
    }

    private interface NestedContract;
}
