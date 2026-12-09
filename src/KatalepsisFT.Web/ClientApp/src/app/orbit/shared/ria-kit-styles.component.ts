// Copied from Katalepsis Rest/ClientApp/src/app/ria/shared/ria-kit-styles.component.ts at commit 9847e4f.
import { ChangeDetectionStrategy, Component, ViewEncapsulation } from '@angular/core';

/**
 * Carries the stylesheets of the design kit (ria-kit.scss, ria-kit-layout.scss, ria-kit-misc.scss, ria-kit-pages.scss) into the page once, unencapsulated, so the shell stylesheet
 * and the kit stylesheet each stay under the per-component style budget. Rendered by the shell; renders nothing itself.
 */
@Component({
  selector: 'app-ria-kit-styles',
  standalone: true,
  changeDetection: ChangeDetectionStrategy.OnPush,
  encapsulation: ViewEncapsulation.None,
  styleUrls: [
    './ria-kit.scss',
    './ria-kit-layout.scss',
    './ria-kit-misc.scss',
    './ria-kit-pages.scss',
  ],
  template: '',
})
export class RiaKitStylesComponent {}
