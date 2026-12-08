// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using Core.Infrastructure.Services;
using Core.Kernel.Constants;
using Core.Kernel.Registrations;
using Processor.Galaxy;

ModuleRegistration registration = new(ModuleType.PROCESSOR, typeof(Consumer));
registration.AddEndpoint("galaxy");
registration.AddEndpoint("galaxy-preview");

/* Created here rather than on the first message, so a BP_GALAXY_API_URL that
   isn't a URL stops the service at startup instead of failing every request. */
GalaxyApi api = new(Environment.GetEnvironmentVariable(GalaxyApi.C_URL_VARIABLE));

IHost host = ProcessorHost.Create(
  args,
  registration,
  services => {
    services.AddSingleton(api);
    services.AddSingleton<IGalaxy, Galaxy>();
  }
);

await host.RunAsync();
