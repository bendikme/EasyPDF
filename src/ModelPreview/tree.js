// The model's structure as a tree. However many parts there are, only the rows in sight exist: a
// hundred thousand scroll like a hundred. Nodes come with what is in them right after them, so all of
// a branch is a stretch of the list, and everything that is asked of a branch is a loop over it.

const rowHeight = 26, step = 14;

export function createTree(root, { words, stateOf, onSelect, onHover, onOpen, onMenu, onEye }) {
  root.innerHTML = `<input type="search"><div class="rows" role="tree" tabindex="0"><div class="all"></div></div><p hidden></p>`;
  const [search, view, nothing] = root.children, all = view.firstChild, pool = [];
  search.placeholder = search.ariaLabel = words.search;
  view.ariaLabel = words.title;
  nothing.textContent = words.nothing;
  let names = [], parents = [], parts = [], label = [], end, depth, open, nodeOf = new Map(), lower = null;
  let rows = new Int32Array(0), match = null, selected = new Set(), at = -1, over = -1, waiting = false;

  function setStructure(tree) {
    ({ names, parents, parts } = tree);
    const n = names.length;
    end = new Int32Array(n); depth = new Uint8Array(n); open = new Uint8Array(n);
    nodeOf = new Map();
    lower = null;
    for (let i = n; i--;) {
      end[i] = Math.max(end[i], i + 1);
      if (parents[i] >= 0) end[parents[i]] = Math.max(end[parents[i]], end[i]);
    }
    // Brothers of the same name get a number.
    const known = new Map(), number = new Int32Array(n);
    for (let i = 0; i < n; i++) {
      depth[i] = parents[i] < 0 ? 0 : Math.min(255, depth[parents[i]] + 1);
      if (parts[i] >= 0) nodeOf.set(parts[i], i);
      const key = parents[i] + "/" + names[i], first = known.get(key);
      if (first === undefined) known.set(key, i); else number[i] = number[first] = Math.max(1, number[first]) + 1;
    }
    const counted = new Map();
    label = names.map((name, i) => {
      const first = known.get(parents[i] + "/" + name);
      if (!number[first]) return name;
      counted.set(first, (counted.get(first) ?? 0) + 1);
      return `${name} (${counted.get(first)})`;
    });
    // Down to where it first divides.
    for (let i = 0; i < n && (parents[i] < 0 || open[parents[i]]); i++) { open[i] = 1; if (end[i] - i > 1 && !only(i)) break; }
    selected.clear();
    at = over = -1;
    search.value = "";
    match = null;
    list();
  }
  const only = i => end[i + 1] === end[i];
  const branches = i => end[i] - i > 1;

  function list() {
    const next = new Int32Array(names.length);
    let count = 0;
    for (let i = 0; i < names.length;) {
      if (match && !match[i]) { i = end[i]; continue; }
      next[count++] = i;
      i = match || open[i] ? i + 1 : end[i];
    }
    rows = next.subarray(0, count);
    all.style.height = count * rowHeight + "px";
    nothing.hidden = count > 0;
    render();
  }
  function find() {
    const wanted = search.value.trim().toLowerCase();
    if (!wanted) match = null;
    else {
      lower ??= label.map(name => name.toLowerCase());
      match = new Uint8Array(names.length);
      // What matches, and the way down to it.
      for (let i = names.length; i--;) {
        if (lower[i].includes(wanted)) match[i] = 1;
        if (match[i] && parents[i] >= 0) match[parents[i]] = 1;
      }
    }
    view.scrollTop = 0;
    list();
  }

  function row() {
    const made = document.createElement("div");
    made.className = "row";
    made.role = "treeitem";
    made.innerHTML = `<i></i><span></span><button tabindex="-1"><svg viewBox="0 0 18 18"><path d="M1.5 9S4 4 9 4s7.5 5 7.5 5S14 14 9 14 1.5 9 1.5 9z"/><circle cx="9" cy="9" r="2.4"/><path class="off" d="M3 15L15 3"/></svg></button>`;
    all.append(made);
    return made;
  }
  function render() {
    const first = Math.max(0, Math.floor(view.scrollTop / rowHeight) - 4), last = Math.min(rows.length, Math.ceil((view.scrollTop + view.clientHeight) / rowHeight) + 4);
    for (let k = 0; k < Math.max(pool.length, last - first); k++) {
      const made = pool[k] ??= row(), i = first + k < last ? rows[first + k] : -1;
      if (made.hidden !== i < 0) made.hidden = i < 0;
      if (i < 0) continue;
      made.node = i;
      made.style.transform = `translateY(${(first + k) * rowHeight}px)`;
      const [arrow, name, eye] = made.children;
      made.style.paddingLeft = 4 + Math.min(depth[i], 20) * step + "px";
      arrow.className = branches(i) ? match || open[i] ? "open" : "shut" : "";
      if (name.textContent !== label[i]) name.textContent = name.title = label[i];
      const { hidden, some } = look(i);
      made.classList.toggle("off", hidden);
      made.classList.toggle("partly", some && !hidden);
      made.classList.toggle("selected", selected.has(i));
      made.classList.toggle("inside", !selected.has(i) && within(i));
      made.classList.toggle("over", over === i);
      made.classList.toggle("at", at === i);
      eye.title = eye.ariaLabel = hidden ? words.show : words.hide;
      made.ariaLevel = depth[i] + 1;
      made.ariaSelected = String(selected.has(i));
      if (branches(i)) made.ariaExpanded = String(!!(match || open[i])); else made.removeAttribute("aria-expanded");
    }
  }
  const soon = () => { if (!waiting) { waiting = true; requestAnimationFrame(() => { waiting = false; render(); }); } };
  function within(i) {
    for (let up = parents[i]; up >= 0; up = parents[up]) if (selected.has(up)) return true;
    return false;
  }
  // Whether all, or some, of what is in a branch is hidden.
  function look(i) {
    let hidden = true, some = false, any = false;
    for (let k = i; k < end[i]; k++) if (parts[k] >= 0) {
      any = true;
      if (stateOf(parts[k]) === 1) some = true; else hidden = false;
      if (some && !hidden) break;
    }
    return { hidden: any && hidden, some };
  }
  function partsIn(nodes) {
    const found = new Set();
    for (const i of nodes) for (let k = i; k < end[i]; k++) if (parts[k] >= 0) found.add(parts[k]);
    return [...found];
  }

  function show(i) {
    for (let up = parents[i]; up >= 0; up = parents[up]) open[up] = 1;
    if (match && !match[i]) { search.value = ""; match = null; }
    list();
    let k = rows.indexOf(i);
    const top = k * rowHeight;
    if (top < view.scrollTop + rowHeight || top > view.scrollTop + view.clientHeight - rowHeight * 2) view.scrollTop = top - view.clientHeight / 2 + rowHeight;
    render();
  }
  function select(i, more) {
    if (!more) selected.clear();
    if (i >= 0) { if (more && selected.has(i)) selected.delete(i); else selected.add(i); at = i; }
    render();
    onSelect(partsIn(selected));
  }
  function toggle(i, on = !open[i]) {
    if (match) return;
    open[i] = on ? 1 : 0;
    list();
  }

  const nodeAt = e => e.target.closest(".row")?.node ?? -1;
  view.addEventListener("scroll", soon, { passive: true });
  new ResizeObserver(soon).observe(view);
  search.addEventListener("input", find);
  search.addEventListener("keydown", e => {
    if (e.key === "Escape" && search.value) { search.value = ""; find(); e.stopPropagation(); }
    if (e.key === "ArrowDown" || e.key === "Enter") { view.focus(); if (rows.length) select(match ? [...rows].find(i => lower[i].includes(search.value.trim().toLowerCase())) ?? rows[0] : rows[0], false); e.preventDefault(); }
  });
  view.addEventListener("click", e => {
    const i = nodeAt(e);
    if (i < 0) return select(-1, false);
    if (e.target.closest("button")) { onEye(partsIn([i]), !look(i).hidden); return render(); }
    if (e.target.tagName === "I" && branches(i)) return toggle(i);
    select(i, e.ctrlKey);
  });
  view.addEventListener("dblclick", e => { const i = nodeAt(e); if (i >= 0 && e.target.tagName !== "I" && !e.target.closest("button")) onOpen(partsIn([i])); });
  view.addEventListener("contextmenu", e => {
    e.preventDefault();
    const i = nodeAt(e);
    if (i < 0) return;
    if (!selected.has(i) && !within(i)) select(i, false);
    onMenu(partsIn(selected), e.clientX, e.clientY);
  });
  view.addEventListener("pointermove", e => {
    const i = nodeAt(e);
    if (i === over) return;
    over = i;
    render();
    onHover(i < 0 ? [] : partsIn([i]));
  });
  view.addEventListener("pointerleave", () => { if (over >= 0) { over = -1; render(); onHover([]); } });
  view.addEventListener("keydown", e => {
    const k = rows.indexOf(at), go = n => { const i = rows[Math.min(rows.length - 1, Math.max(0, n))]; if (i !== undefined) { select(i, false); show(i); } };
    if (e.key === "ArrowDown") go(k + 1);
    else if (e.key === "ArrowUp") go(k - 1);
    else if (e.key === "PageDown") go(k + Math.floor(view.clientHeight / rowHeight));
    else if (e.key === "PageUp") go(k - Math.floor(view.clientHeight / rowHeight));
    else if (e.key === "Home") go(0);
    else if (e.key === "End") go(rows.length - 1);
    else if (e.key === "ArrowRight" && at >= 0) { if (branches(at) && !open[at]) toggle(at, true); else if (branches(at)) go(k + 1); }
    else if (e.key === "ArrowLeft" && at >= 0) { if (branches(at) && open[at] && !match) toggle(at, false); else if (parents[at] >= 0) go(rows.indexOf(parents[at])); }
    else if (e.key === "Enter" && selected.size) onOpen(partsIn(selected));
    else return;
    e.preventDefault();
    e.stopPropagation();
  });

  return {
    setStructure, render,
    get selected() { return partsIn(selected); },
    get rows() { return rows.length; },
    // From the model: a part was clicked, or is under the pointer.
    pick(part, more) {
      const i = part === null ? -1 : nodeOf.get(part) ?? -1;
      if (i < 0) return more || select(-1, false);
      select(i, more);
      show(i);
    },
    hover(part) {
      const i = part === null ? -1 : nodeOf.get(part) ?? -1;
      if (i === over) return;
      over = i;
      render();
    },
    nameOf(some) { const i = some.length === 1 ? nodeOf.get(some[0]) : undefined; return i === undefined ? null : label[i]; }
  };
}
