// Copied from Katalepsis Rest/ClientApp/src/app/strategy-research/shared/utc.pipe.ts at commit 9847e4f.
import { Pipe, PipeTransform } from '@angular/core';
import { utc } from './utc';

/** `value | researchUtc | date: ...` reads an offset-less API timestamp as UTC. */
@Pipe({ name: 'researchUtc', standalone: true })
export class ResearchUtcPipe implements PipeTransform {
  transform(value: string | null | undefined): string | undefined {
    return utc(value);
  }
}
