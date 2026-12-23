using System.Text;
using BackWave.PackageConsumer;

Console.WriteLine($"job wire: {Encoding.UTF8.GetString(PingWire.Serialize(new Ping("p-1")))}");
#if WITH_AGENTS
Console.WriteLine($"agent definition: {CountAgent.Definition.Name}");
#endif
