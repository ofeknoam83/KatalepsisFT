// Copied from Katalepsis Rest/ClientApp/src/app/ria/ria.module.ts at commit 9847e4f.
// Changed: routes only (no NgModule); mounted lazily at `orbit` in app.routes.ts.
import { importProvidersFrom } from '@angular/core';
import { Routes } from '@angular/router';
import { NzModalModule } from 'ng-zorro-antd/modal';
import { RiaPromptService } from './shared/ria-prompt.service';
import { RiaShellComponent } from './shell/ria-shell.component';

// Orbit (RIA and SMA accounts). Everything of the area lives under src/app/orbit; the edits outside it are the lazy
// route in app.routes.ts and the side-menu group in layout/shell.ts.
export const ORBIT_ROUTES: Routes = [
  {
    path: '',
    component: RiaShellComponent,
    // The confirmation dialogs open through ng-zorro's modal service, which this app does not provide at the root.
    providers: [importProvidersFrom(NzModalModule), RiaPromptService],
    children: [
      {
        path: '',
        pathMatch: 'full',
        loadComponent: () => import('./home/ria-home.component').then((m) => m.RiaHomeComponent),
      },
      {
        path: 'firms/new',
        loadComponent: () =>
          import('./firms/firm-wizard.component').then((m) => m.FirmWizardComponent),
      },
      {
        path: 'firms/:id',
        loadComponent: () =>
          import('./firms/firm-detail.component').then((m) => m.FirmDetailComponent),
      },
      {
        path: 'accounts/new',
        loadComponent: () =>
          import('./accounts/account-wizard.component').then((m) => m.AccountWizardComponent),
      },
      {
        path: 'accounts/:id',
        loadComponent: () =>
          import('./accounts/account-detail.component').then((m) => m.AccountDetailComponent),
      },
      {
        path: 'models',
        loadComponent: () =>
          import('./library/model-library.component').then((m) => m.ModelLibraryComponent),
      },
      {
        path: 'models/:id',
        loadComponent: () =>
          import('./library/model-detail.component').then((m) => m.ModelDetailComponent),
      },
      {
        path: 'backtests/:id',
        loadComponent: () =>
          import('./backtests/backtest-detail.component').then((m) => m.BacktestDetailComponent),
      },
      {
        path: 'proposals',
        loadComponent: () =>
          import('./proposals/proposals-list.component').then((m) => m.ProposalsListComponent),
      },
      {
        path: 'proposals/:id',
        loadComponent: () =>
          import('./proposals/proposal-detail.component').then((m) => m.ProposalDetailComponent),
      },
      {
        path: 'execution',
        loadComponent: () =>
          import('./execution/execution.component').then((m) => m.ExecutionComponent),
      },
    ],
  },
  { path: '**', redirectTo: '/orbit' },
];
