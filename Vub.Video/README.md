# Vub.Video (C#)

Клиент публичного API Video Unique Booster. .NET 8, без зависимостей.

Выполните команды в папке своего проекта.

```
git clone https://github.com/TekoSoftware/vub-sdk-csharp ../vub-sdk-csharp
dotnet pack ../vub-sdk-csharp/Vub.Video -o ../vub-nuget
dotnet add package Vub.Video --source ../vub-nuget
```

Другой адрес сервера задаёт свойство `BaseUrl` в `VubOptions`;
без него библиотека берёт адрес из переменной окружения `VUB_API_URL`,
а без неё - `https://cloud.videouniquebooster.com`. API-ключ передаёт свойство `Key`.

```csharp
using Vub.Video;

var client = new VubClient(new VubOptions { Key = "vub_...", Project = 1042 });
var task = await client.CreateAndWaitAsync("clip.mp4", new CreateOptions
{
    OnProgress = p => Console.WriteLine($"{p.Percent} {p.State}"),
});
Console.WriteLine(task.Url);
```
