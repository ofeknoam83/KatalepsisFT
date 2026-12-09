// Copied from Katalepsis Rest/ClientApp/src/app/ria/shell/ria-shell.component.ts at commit 9847e4f.
import {
  ChangeDetectionStrategy,
  Component,
  OnInit,
  ViewEncapsulation,
  inject,
} from '@angular/core';
import { RouterOutlet } from '@angular/router';
import { NzAlertModule } from 'ng-zorro-antd/alert';
import { NzButtonModule } from 'ng-zorro-antd/button';
import { NzIconService } from 'ng-zorro-antd/icon';
import { NzSkeletonModule } from 'ng-zorro-antd/skeleton';
import { ORBIT_ICONS } from '../shared/orbit-icons';
import { RiaKitStylesComponent } from '../shared/ria-kit-styles.component';
import { RiaSessionService } from '../shared/ria-session.service';

/**
 * Frame of the area: the platform banner (area disabled, unavailable or database not ready) and the router
 * outlet of the pages. The four section links (Overview, Models, Proposals, Execution) live in the side menu
 * of the Fund Terminal shell.
 */
@Component({
  selector: 'app-ria-shell',
  changeDetection: ChangeDetectionStrategy.OnPush,
  encapsulation: ViewEncapsulation.None,
  imports: [RouterOutlet, NzAlertModule, NzButtonModule, NzSkeletonModule, RiaKitStylesComponent],
  styleUrl: './ria-shell.component.scss',
  template: `
    <div class="ria" data-testid="ria-shell">
      <app-ria-kit-styles />

      @switch (session.availability()) {
        @case ('checking') {
          <nz-skeleton [nzActive]="true" [nzParagraph]="{ rows: 6 }" />
        }
        @case ('disabled') {
          <nz-alert
            nzType="warning"
            nzShowIcon
            data-testid="ria-banner-disabled"
            nzMessage="Orbit is disabled"
            nzDescription="The area is switched off on this environment. Enable Orbit in the API configuration and restart the API."
            [nzAction]="retry"
          />
        }
        @case ('unavailable') {
          <nz-alert
            nzType="error"
            nzShowIcon
            data-testid="ria-banner-unavailable"
            nzMessage="Orbit is unavailable"
            nzDescription="The API answered 503. The Orbit service or its database is not reachable right now."
            [nzAction]="retry"
          />
        }
        @case ('databaseNotReady') {
          <nz-alert
            nzType="warning"
            nzShowIcon
            data-testid="ria-banner-database"
            nzMessage="Orbit database is not ready"
            nzDescription="The area is enabled but its migrations have not been applied yet. Start the API once with the Orbit database reachable, then retry."
            [nzAction]="retry"
          />
        }
        @default {
          <router-outlet />
        }
      }
      <ng-template #retry>
        <button nz-button nzSize="small" data-testid="ria-banner-retry" (click)="session.check()">
          Retry
        </button>
      </ng-template>
    </div>
  `,
})
export class RiaShellComponent implements OnInit {
  public readonly session: RiaSessionService = inject(RiaSessionService);

  constructor() {
    // Icons are registered here, not app-wide, so they travel with the lazy Orbit chunk.
    inject(NzIconService).addIcon(...ORBIT_ICONS);
  }

  ngOnInit(): void {
    this.session.check();
  }
}
