using Xunit;

namespace SeiMonitor.Tests;

/// <summary>
/// Classes que criam janelas WPF rodam em série: o carregamento de XAML (PackagePart) não é
/// thread-safe e falha com NullReferenceException quando várias threads STA o fazem ao mesmo tempo.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WpfCollection
{
    public const string Name = "WPF";
}
