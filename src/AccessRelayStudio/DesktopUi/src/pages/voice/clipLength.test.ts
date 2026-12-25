import { expect, test } from 'vitest';
import { clipAdvice } from './clipLength';

const text = '';
test('says what to change only when a saved clip does not suit the model', () => {
  const range = { min: 5, max: 20, uses: 10, text };
  expect(clipAdvice(range, 3_200)).toBe('This voice’s clip is 3.2 seconds long. This model’s maker recommends at least 5.');
  expect(clipAdvice(range, 15_000)).toBe('This voice’s clip is 15.0 seconds long. This model uses up to 10 of it.');
  expect(clipAdvice({ min: 3, max: 10, text }, 12_000)).toContain('recommends up to 10.');
  for (const length of [4_960, 8_000, 10_040]) expect(clipAdvice(range, length)).toBe('');
  expect(clipAdvice({ min: null, max: null, uses: null, text }, 1_000)).toBe('');
  expect(clipAdvice(null, 1_000)).toBe('');
  expect(clipAdvice(range)).toBe('');
});
