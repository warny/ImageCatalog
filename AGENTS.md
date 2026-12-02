# AGENTS Guidelines

This project targets **.NET 9**.

---

## Documentation  
- All classes and methods **must be documented in English**, including private ones.  
- Methods that handle **data streams** or **binary data transformations** must include clear comments.  

---

## Design Principles  
- Follow the **separation of concerns** principle:  
  - **Data classes** should only hold data.  
  - **Processing classes** should contain logic.  
- Processing logic should rely on **interfaces**, including **generic interfaces** where appropriate.  

---

## Testing  
- Every change must include a corresponding **test**.  
- When a **project** is modified, you **must** execute all tests from the projects to make sure that the project is still working. 
**If a test fails**, you must fix the project until all tests pass.
- **Utils is referenced in all other projects**. If you modify the **Utils** project, you must execute all tests from all other projects 
to make sure that the modification does not break any other project. **If a test fails**, you must fix the utils project until all tests pass. 
- You must not modify existing tests merely to accommodate a production-code change. An existing test may be corrected when it is itself demonstrably incorrect or non-deterministic, provided the protected invariant and assertion strength are preserved.
- The only exception is when modifying **library metadata** or **library documentation**. 
 
## Coding Standards  
- Arrays must use **bracket syntax** (`[]`).  
- For numeric math calls, prefer static methods on floating-point types (for example `double.Sin`) over `System.Math` when available through `IFloatingPoint<T>` and related interfaces.  
- When selecting numeric helper methods, first validate that the target type implements the required numeric interface (such as `IFloatingPoint<T>`) and then resolve methods from that concrete type.  
- If a method uses `params` and elements are read sequentially, prefer `params IEnumerable<T>`.  
- File-reading methods must **only open the file** and then delegate content processing to a dedicated method.  
- Large `switch` statements (more than **10 cases** or **30 lines**) must be replaced by either:  
  - `Dictionary<case, method>` (each method handling one case), or  
  - `Dictionary<case, class>` depending on code complexity.  
- Code indentation must use **spaces, 4 per level**.  

---

## Detailed version (reference)

### TODO files

If a modification fixex an issue listed in a TODO file, you must mark the issue as fiwed. If alll issues in a TODO file are fixed, rename the file as **DONE-yyyy-mm-dd(x).md**
where yyyy-mm-dd is the current date and (x) is the file index if several files are fixed within the same day.

### Final output

Report:
- list of modified files,
- summary of improvements,
- any manual follow-up required (e.g. updating GitHub “About” panel).
