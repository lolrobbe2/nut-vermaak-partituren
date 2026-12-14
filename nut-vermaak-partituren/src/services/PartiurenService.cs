using Microsoft.Extensions.Hosting;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace nut_vermaak_partituren.service
{
    public class PartiturenService : IHostedService
    {
        public IReadOnlyList<string> GetGroups()
        {
            return new[]
            {
                "Orkest",
                "Drumband",
                "InstapOrkest"
            };
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }
    }
}