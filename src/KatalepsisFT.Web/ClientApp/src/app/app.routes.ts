import { Routes } from '@angular/router';
import { adminOnly, hasSession, signedIn, signedOut } from './core/guards';

export const routes: Routes = [
  { path: 'login', canActivate: [signedOut], loadComponent: () => import('./pages/login.page').then((m) => m.LoginPage) },
  {
    path: 'change-password',
    canActivate: [hasSession],
    loadComponent: () => import('./pages/change-password.page').then((m) => m.ChangePasswordPage),
  },
  {
    path: '',
    canActivate: [signedIn],
    loadComponent: () => import('./layout/shell').then((m) => m.Shell),
    children: [
      { path: '', pathMatch: 'full', loadComponent: () => import('./pages/home.page').then((m) => m.HomePage) },
      { path: 'funds/:fundId', loadComponent: () => import('./funds/fund-overview.page').then((m) => m.FundOverviewPage) },
      { path: 'funds/:fundId/holdings', loadComponent: () => import('./funds/fund-holdings.page').then((m) => m.FundHoldingsPage) },
      { path: 'funds/:fundId/performance', loadComponent: () => import('./funds/fund-performance.page').then((m) => m.FundPerformancePage) },
      { path: 'funds/:fundId/risk', loadComponent: () => import('./funds/fund-risk.page').then((m) => m.FundRiskPage) },
      { path: 'funds/:fundId/liquidity', loadComponent: () => import('./funds/fund-liquidity.page').then((m) => m.FundLiquidityPage) },
      { path: 'funds/:fundId/trading', loadComponent: () => import('./trading/fund-trading.page').then((m) => m.FundTradingPage) },
      { path: 'funds/:fundId/reports', loadComponent: () => import('./funds/fund-reports.page').then((m) => m.FundReportsPage) },
      { path: 'funds/:fundId/alerts', loadComponent: () => import('./funds/fund-alerts.page').then((m) => m.FundAlertsPage) },
      { path: 'funds/:fundId/compliance', loadComponent: () => import('./funds/fund-compliance.page').then((m) => m.FundCompliancePage) },
      { path: 'funds/:fundId/structure', canActivate: [adminOnly], loadComponent: () => import('./funds/fund-structure.page').then((m) => m.FundStructurePage) },
      { path: 'funds/:fundId/connections', canActivate: [adminOnly], loadComponent: () => import('./funds/fund-connections.page').then((m) => m.FundConnectionsPage) },
      { path: 'funds/:fundId/assets/:symbol', loadComponent: () => import('./funds/asset.page').then((m) => m.AssetPage) },
      { path: 'sleeves/:sleeveId', loadComponent: () => import('./funds/sleeve.page').then((m) => m.SleevePage) },
      { path: 'managers/:managerId', loadComponent: () => import('./funds/manager.page').then((m) => m.ManagerPage) },
      { path: 'orbit', loadChildren: () => import('./orbit/orbit.routes').then((m) => m.ORBIT_ROUTES) },
      { path: 'admin/users', canActivate: [adminOnly], loadComponent: () => import('./pages/users.page').then((m) => m.UsersPage) },
      { path: 'admin/strategy-keys', canActivate: [adminOnly], loadComponent: () => import('./pages/strategy-keys.page').then((m) => m.StrategyKeysPage) },
      { path: 'admin/audit', canActivate: [adminOnly], loadComponent: () => import('./pages/audit.page').then((m) => m.AuditPage) },
      { path: 'admin/funds/new', canActivate: [adminOnly], loadComponent: () => import('./pages/new-fund.page').then((m) => m.NewFundPage) },
      {
        path: 'admin/system',
        canActivate: [adminOnly],
        loadComponent: () => import('./pages/system-status.page').then((m) => m.SystemStatusPage),
      },
    ],
  },
  { path: '**', redirectTo: '' },
];
