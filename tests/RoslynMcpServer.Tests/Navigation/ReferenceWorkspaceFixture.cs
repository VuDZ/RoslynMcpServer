using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcpServer.Diagnostics;
using RoslynMcpServer.Tools;
using Xunit;

namespace RoslynMcpServer.Tests.Navigation;

public sealed class ReferenceWorkspaceFixture : IAsyncLifetime
{
    public NavigationTools Tools { get; }

    public string SharedPath => Path.Combine(_root, "Shared.cs");

    public ReferenceWorkspaceFixture()
    {
        MsBuildBootstrapper.Register();
        _manager = SolutionManagerTestFactory.Create();
        Tools = new NavigationTools(_manager, NullLogger<NavigationTools>.Instance);
    }

    public async Task InitializeAsync()
    {
        var linked = Directory.CreateDirectory(Path.Combine(_root, "Linked"));
        var project = Path.Combine(_root, "App.csproj");
        File.WriteAllText(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <DefineConstants>APP</DefineConstants>
              </PropertyGroup>
              <ItemGroup><ProjectReference Include="Linked/Linked.csproj" /></ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(linked.FullName, "Linked.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup><Compile Include="../Shared.cs" Link="Shared.cs" /></ItemGroup>
            </Project>
            """);
        File.WriteAllText(SharedPath, Source);
        File.WriteAllText(Path.Combine(_root, "Broken.cs"), """
            namespace Other;
            internal class Broken
            {
                public void Run(MissingReceiver receiver)
                {
                    receiver.Render();
                    receiver.Unbound();
                }
            }
            """);
        var load = await _manager.LoadAndPrepareAsync(project, false, CancellationToken.None);
        Assert.NotNull(load.Solution);
    }

    public async Task DisposeAsync()
    {
        await _manager.ClearWorkspaceAsync();
        Directory.Delete(_root, recursive: true);
    }

    public (int Line, int Column) Position(string needle)
    {
        var offset = Source.IndexOf(needle, StringComparison.Ordinal);
        Assert.True(offset >= 0);
        var position = SourceText.From(Source).Lines.GetLinePosition(offset);
        return (position.Line + 1, position.Character + 1);
    }

    private const string Source = """
        #if APP
        using Active = Demo.First;
        using Receiver = Demo.Derived;
        using Input = System.String;
        #else
        using Active = Demo.Second;
        using Receiver = Demo.Base;
        using Input = System.Int32;
        #endif

        namespace Left { internal class Key { } }
        namespace Right { internal class Key { } }

        namespace Demo
        {
            internal static class First { public static void Ping() { } }
            internal static class Second { public static void Ping() { } }

            internal class Base
            {
                public virtual void Visit() { }
                public virtual void Score(int value) { }
                public virtual void Score(string value) { }
            }

            internal class Derived : Base
            {
                public override void Visit() { }
                public override void Score(int value) { }
                public override void Score(string value) { }
            }

            internal static class Commands
            {
                public static void Dispatch(Left.Key key) { }
                public static void Dispatch(Right.Key key) { }
                public static void Dispatch(ref Left.Key key) { }
                public static void Dispatch<T>(Left.Key key) { }
                public static void Dispatch<T, U>(Left.Key key) { }
                public static void Render(this Derived item) { }
                public static void Unbound(this Derived item) { }
                public static bool CheckShape(this string text) => true;

                public static void Run(Base parent, Derived child)
                {
                    child.Render(); child.Render();
                    parent.Visit();
                    child.Visit();
                    Receiver selected = child;
                    selected.Visit();
                    Input value = default;
                    selected.Score(value);
                    Active.Ping();
                    _ = nameof(Commands.CheckShape);
                    "text".CheckShape(1);
                }
            }
        }
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "References-" + Guid.NewGuid().ToString("N"));
    private readonly SolutionManager _manager;
}
