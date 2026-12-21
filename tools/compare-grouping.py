"""Reproduce synthetic score profiles and the multiple-comparisons experiment (no photos)."""
from collections import Counter
from random import Random
from math import sqrt

# Expected identity (-1 for a novel identity), then (anchor cosines, best solid cosine).
profiles = [
    (0, [([.85], -.5)]),
    (0, [([-.4, .94], .42)]),
    (0, [([.94, -.4], .42)]),
    (0, [([.1, .87, .11], .8), ([.23], .26)]),
    (0, [([.38], .48), ([.21], .47)]),
    (1, [([.12], .82), ([.72], .75)]),
    (0, [([.12], .82), ([.72], .75)]),
    (-1, [([.2], .28)]),
    (-1, [([.12], .79)]),
    (-1, [([.37], .75), ([.36], .74)]),
    (0, [([.5], .5), ([.49], .49)]),
    (1, [([.36] * 40, .37), ([.9], .9)]),
    (-1, [([.1] * 40, .1)]),
]


def decide(method, people):
    """Return winner, new person or explicit abstention."""
    ranked = []
    for i, (anchors, solid) in enumerate(people):
        a = max(anchors)
        r = max(a, solid)
        corroborated = sorted(anchors)[-2] if len(anchors) > 1 else a
        score = dict(A=r, B=r, C=a, D=min(a, r), E=corroborated)[method]
        ranked.append((score, i, anchors[0] if method == 'A' else a))
    ranked.sort(reverse=True)
    s, i, support = ranked[0]
    if s < .35:
        return -1
    if support < .35 or (len(ranked) > 1 and s - ranked[1][0] < .02):
        return None
    return i


for method in 'ABCDE':
    results = Counter()
    for truth, candidates in profiles:
        winner = decide(method, candidates)
        results['ambiguous' if winner is None else 'duplicate' if winner == -1 and truth >= 0
                else 'novel' if winner == -1 else 'correct' if winner == truth else 'wrong'] += 1
    print(method, results)

rng = Random(42)
# Coordinate along a fixed unit target for independent random unit vectors.
maxima = Counter()
for _ in range(1000):
    best = -1
    for n in range(1, 41):
        v = [rng.gauss(0, 1) for _ in range(128)]
        best = max(best, v[0] / sqrt(sum(x*x for x in v)))
        if n in (1, 2, 5, 10, 40):
            maxima[n] += best / 1000
print(maxima)
