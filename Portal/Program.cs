using AntDesign;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Portal;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.Services.AddAntDesign();
builder.Services.AddScoped(_ => new HttpClient
{
    BaseAddress = new Uri(new Uri(builder.HostEnvironment.BaseAddress), "/client/")
});
builder.Services.AddScoped<ClientApi>();
await builder.Build().RunAsync();
