// Отдельный процесс окна завершает работу сразу после назначения перезапуска.
// Путь только из собственного теста CI; IPC службы его не принимает.
#:project ../../desktop/src/Client.Infrastructure/Client.Infrastructure.csproj

using System.Globalization;
using PrivateGateway.Client.Infrastructure.Service;

new AppRelauncher(args[1], Environment.ProcessId).RelaunchAfter(int.Parse(args[0], CultureInfo.InvariantCulture));
