using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

[assembly: AssemblyTitle("Puente")]
[assembly: AssemblyDescription("Escritorio remoto entre equipos Windows")]
[assembly: AssemblyProduct("Puente")]
[assembly: AssemblyCompany("Puente")]
[assembly: AssemblyVersion("1.3.0.0")]
[assembly: AssemblyFileVersion("1.3.0.0")]
[assembly: ComVisible(false)]
// Sin esto, WPF se comporta como en .NET 4.0 y no se adapta a pantallas con escalas distintas.
[assembly: TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]
