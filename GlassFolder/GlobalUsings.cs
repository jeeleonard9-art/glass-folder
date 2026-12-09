// 统一的基础命名空间。故意不引入 System.Drawing / System.Windows.Forms，
// 避免与 WPF 的 Point / Color / Image / TextBox 等类型产生歧义；
// 托盘相关代码在 App.cs 里用 using 显式引入。
global using System;
global using System.Collections.Generic;
global using System.IO;
global using System.Linq;
global using System.Threading;
global using System.Threading.Tasks;
