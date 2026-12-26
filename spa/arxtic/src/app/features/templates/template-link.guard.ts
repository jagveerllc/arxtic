import { inject } from '@angular/core';
import { type CanActivateFn, Router } from '@angular/router';
import { Workspaces } from '@jagveerllc/platform/shell';

/** `/templates/:key` opens that template's form in the last workspace used, else the personal one. */
export const templateLinkGuard: CanActivateFn = async (route) => {
  const workspaces = inject(Workspaces);
  const router = inject(Router);
  await workspaces.ensureLoaded();
  const slug = workspaces.homeSlug();
  return slug
    ? router.createUrlTree(['/w', slug, 'templates'], {
        queryParams: { template: route.paramMap.get('key') },
      })
    : router.parseUrl(workspaces.home);
};
