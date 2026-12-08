using CommonSync.Contracts;

namespace CommonSync.Providers;

public sealed class ResourceProviderServer<TActor>(ProviderRegistration registration, IProviderDispatcher dispatcher, IResourceProviderBackend<TActor> backend)
    : ProviderServer<TActor>(registration, dispatcher, backend, [ModuleId.Resources, ModuleId.Metadata]) where TActor : class;

public sealed class AppearanceProviderServer<TActor>(ProviderRegistration registration, IProviderDispatcher dispatcher, IAppearanceProviderBackend<TActor> backend)
    : ProviderServer<TActor>(registration, dispatcher, backend, [ModuleId.Customization, ModuleId.Equipment, ModuleId.Visibility, ModuleId.Parameters, ModuleId.Materials]) where TActor : class;
