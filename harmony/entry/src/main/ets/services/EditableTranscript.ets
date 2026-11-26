function commonStart(left: string, right: string): number {
  let index = 0;
  while (index < left.length && index < right.length && left[index] === right[index]) { index++; }
  return index;
}

// Locate the end of the old partial in a revised one. Recognition can insert or
// remove words before that end. Prefer the nearest length when alignments tie.
function coveredPrefix(old: string, next: string): number {
  const start = commonStart(old, next);
  if (start === old.length || start === next.length) { return start; }
  const drift = 32;
  const rows = old.length - start;
  const columns = Math.min(next.length - start, rows + drift);
  if (rows > columns + drift) { return next.length; }
  let previous = new Array<number>(columns + 1);
  let current = new Array<number>(columns + 1);
  for (let j = 0; j <= columns; j++) { previous[j] = j; }
  for (let i = 1; i <= rows; i++) {
    const first = Math.max(1, i - drift);
    const last = Math.min(columns, i + drift);
    current[first - 1] = first === 1 ? i : Infinity;
    for (let j = first; j <= last; j++) {
      const replacement = old[start + i - 1] === next[start + j - 1] ? 0 : 1;
      current[j] = Math.min(previous[j] + 1, current[j - 1] + 1, previous[j - 1] + replacement);
    }
    if (last < columns) { current[last + 1] = Infinity; }
    const swap = current;
    current = previous;
    previous = swap;
  }
  let best = Math.min(rows, columns);
  for (let j = Math.max(0, rows - drift); j <= columns; j++) {
    if (previous[j] < previous[best] ||
      (previous[j] === previous[best] && Math.abs(j - rows) < Math.abs(best - rows))) { best = j; }
  }
  const end = start + best;
  const nextChar = next.charCodeAt(end);
  return nextChar >= 0xDC00 && nextChar <= 0xDFFF ? end + 1 : end;
}

// Project the confirmed/partial boundary through a user's replacement in the editor.
function editedBoundary(before: string, after: string, boundary: number): number {
  const same = commonStart(before, after);
  if (boundary <= same) { return boundary; }
  let tail = 0;
  while (tail < before.length - same && tail < after.length - same &&
    before[before.length - tail - 1] === after[after.length - tail - 1]) { tail++; }
  return boundary >= before.length - tail ? boundary + after.length - before.length : same;
}

export class EditableTranscript {
  private confirmed: string = '';
  private partial: string = '';
  private displayed: string = '';
  private fixed: string = '';
  private stableDisplayLength: number = 0;
  private editedPartial: string = '';
  private correction: string = '';

  recognize(text: string, confirmedLength: number): string {
    const length = Math.min(text.length, Math.max(0, confirmedLength));
    if (length < this.confirmed.length || !text.startsWith(this.confirmed)) { return this.displayed; }
    if (length > this.confirmed.length) {
      const start = this.confirmed.length;
      const covered = start + this.covered(text.slice(start));
      if (covered > length) {
        // A callback may confirm only the beginning of a corrected partial.
        // Its other words remain covered until their own confirmation arrives.
        const boundary = coveredPrefix(text.slice(start, length), this.correction);
        this.correction = this.correction.slice(boundary);
        this.stableDisplayLength += boundary;
        this.editedPartial = text.slice(length, covered);
      } else {
        this.fixed += text.slice(covered, length);
        this.editedPartial = '';
        this.correction = '';
        this.stableDisplayLength = this.fixed.length;
      }
      this.confirmed = text.slice(0, length);
    }
    this.partial = text.slice(length);
    this.displayed = this.fixed + this.partial.slice(this.covered(this.partial));
    return this.displayed;
  }

  edit(text: string): void {
    if (this.displayed === text) { return; }
    if (this.partial || this.editedPartial) {
      this.stableDisplayLength = editedBoundary(this.displayed, text, this.stableDisplayLength);
      this.correction = text.slice(this.stableDisplayLength);
      // Keep the longer reference when another edit occurs during a retracted interim.
      if (this.partial.length >= this.editedPartial.length || this.covered(this.partial) < this.partial.length) {
        this.editedPartial = this.partial;
      }
    } else {
      this.stableDisplayLength = text.length;
    }
    this.fixed = text;
    this.displayed = text;
  }

  private covered(text: string): number {
    if (this.editedPartial && this.correction.length > this.editedPartial.length &&
      text.startsWith(this.correction)) { return this.correction.length; }
    return coveredPrefix(this.editedPartial, text);
  }
}
