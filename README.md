# C.A.T 服务器静态网站

本项目使用普通 HTML、CSS 和 JavaScript，可部署到 GitHub Pages 等静态托管服务。无需运行 .NET、启动后端服务器或重启服务；网站文件推送并由 Pages 重新部署后，访客即可看到更新。

## 发布每周报刊

只有有权修改项目仓库的维护者可以发布报刊：

1. 将 JPG、PNG 或 GIF 图片放入 `weekly-images` 文件夹。
2. 编辑 `weekly-data.js`，在 `window.CAT_WEEKLY_BULLETINS` 数组中添加记录：

   ```javascript
   window.CAT_WEEKLY_BULLETINS = [
       { image: "weekly-images/2026-12-02.jpg", description: "填写本期报刊的事件描述。" }
   ];
   ```

3. 报刊按从新到旧排列，最多填写 7 条记录。保存并推送到仓库，等待 GitHub Pages 完成部署。

`image` 是相对于网站目录的图片路径。描述使用 JavaScript 字符串；若描述中含有英文双引号，请写成 `\"`。

## 静态托管限制

纯静态网站没有服务端账户数据库、网页登录、邮件验证或网页图片上传。浏览器中保存的账户无法跨设备共享，也不能可靠地验证管理员身份；不要把密码或密钥写入网站文件。报刊通过受信任的仓库维护者修改图片与数据文件，然后重新部署给所有访客。

如果需要共享账户、浏览器内管理员登录或在线上传，请部署带后端的服务器，而不是仅使用 GitHub Pages。
