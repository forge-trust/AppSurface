<#ftl output_format="HTML" auto_esc=true>
<#-- Synthetic username/password control. Replace with a reviewed upstream member for live tests. -->
<#import "template.ftl" as layout>
<@layout.registrationLayout; section>
  <#if section == "header">
    ${msg("loginAccountTitle")}
  <#elseif section == "form">
    <form id="kc-form-login" action="${url.loginAction}" method="post">
      <label for="username">${msg("username")}</label>
      <input id="username" name="username" autocomplete="username">
      <label for="password">${msg("password")}</label>
      <input id="password" name="password" type="password" autocomplete="current-password">
      <input id="kc-login" type="submit" value="${msg("doLogIn")}">
    </form>
  </#if>
</@layout.registrationLayout>
