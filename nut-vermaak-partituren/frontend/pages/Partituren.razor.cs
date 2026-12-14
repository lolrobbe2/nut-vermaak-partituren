using Microsoft.AspNetCore.Components.Authorization;
using nut_vermaak_partituren.Permissions;
using nut_vermaak_partituren.service;
using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;

namespace nut_vermaak_partituren.frontend.pages
{
    public partial class Partituren
    {
        private IReadOnlyList<string> _groups = Array.Empty<string>();
        private bool _canRead;
        private bool _canUpload;

        public Partituren(PartiturenService partituren)
        {
            PartiturenService = partituren;
        }

        protected override async Task OnInitializedAsync()
        {
            _groups = PartiturenService.GetGroups();

            AuthenticationState authenticationState =
                await AuthenticationStateProvider.GetAuthenticationStateAsync();

            ClaimsPrincipal user = authenticationState.User;

            _canRead = await Permissions.HasPermissionAsync(user, FilePermission.Read);
            _canUpload = await Permissions.HasPermissionAsync(user, FilePermission.Upload);
        }
    }
}
