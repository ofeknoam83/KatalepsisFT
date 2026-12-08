import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { NzAlertModule } from 'ng-zorro-antd/alert';
import { CompliancePanel } from '../compliance/compliance-panel';
import { pageData } from '../shared/page-data';
import { PageHead } from '../shared/page-head';
import { FundTabs } from './fund-tabs';
import { FundsApi } from './funds.api';

@Component({
  selector: 'app-fund-compliance-page',
  imports: [NzAlertModule, PageHead, FundTabs, CompliancePanel],
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    @if (page.failed()) {
      <nz-alert nzType="error" nzMessage="Could not load the fund." nzShowIcon />
    }
    @if (page.data(); as d) {
      <app-page-head [crumbs]="[{ label: d.fund.name, link: ['/funds', d.fund.id] }, { label: 'Compliance' }]" [title]="d.fund.name" [renameUrl]="'/api/funds/' + d.fund.id + '/name'" renameWhat="the fund" [demo]="d.fund.isDemo" sub="Addresses and transfers checked against sanctions lists, and what was decided about each flag" [asOf]="d.asOf" [showFilter]="false" />
      <app-fund-tabs [fundId]="d.fund.id" />
      <app-compliance-panel [fundId]="d.fund.id" />
    }
  `,
})
export class FundCompliancePage {
  private readonly api = inject(FundsApi);

  protected readonly page = pageData((params) => this.api.overview(Number(params.get('fundId')), 'All'));
}
