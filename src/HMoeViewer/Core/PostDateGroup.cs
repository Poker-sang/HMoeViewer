using System;
using System.Collections.Generic;

namespace HMoeViewer.Core;

public sealed record PostDateGroup(DateOnly Date, IReadOnlyList<PostItemViewModel> Items);
