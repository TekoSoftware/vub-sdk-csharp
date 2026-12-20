# Vub.Video (C#)

Клиент публичного API Video Unique Booster. .NET 8, без зависимостей.

```
dotnet add package Vub.Video
```

```csharp
using Vub.Video;

var client = new VubClient(new VubOptions { Key = "vub_...", Project = 1042 });
var task = await client.CreateAndWaitAsync("clip.mp4", new CreateOptions
{
    OnProgress = p => Console.WriteLine($"{p.Percent} {p.State}"),
});
Console.WriteLine(task.Url);
```
